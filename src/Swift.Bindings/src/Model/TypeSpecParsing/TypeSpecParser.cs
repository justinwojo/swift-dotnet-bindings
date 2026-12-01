// Copyright (c) Microsoft Corporation.
// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;
using System.IO;


namespace BindingsGeneration;

/// <summary>
/// A class to parse swift type specifications into the TypeSpec type
/// The TypeSpec language is a little language to represent a swift type.
/// It will lool like:
/// typespec: [attribute]*[inout][any][typelable]typespec[generic-clause]['?']
/// typespec: tuple-typespec|named-typespec|func-typespec|protocol-list-type-spec
/// tuple-typespec:'('typespec-list')'
/// named-typespec: name
/// func-type-spec: ypespec [async][throws]t '->' typespec
/// protocol-list-type-spec: named-typespec &amp; named-typespec [&amp; named-type-spec]*
/// generic-clause: '<' typespec-list '>'
/// typespeclist: typespec [',' typespec]*
/// attribute @name['(' parameters ')']
/// </summary>
public class TypeSpecParser
{
    TextReader reader;
    TypeSpecTokenizer tokenizer;

    /// <summary>
    /// Private constructor for a TypeSpecParser using the supplied TextReader as a source
    /// </summary>
    TypeSpecParser(TextReader reader)
    {
        this.reader = reader;
        tokenizer = new TypeSpecTokenizer(reader);
    }

    /// <summary>
    /// Private utility method to parse and return a TypeSpec
    /// </summary>
    TypeSpec? Parse()
    {
        // This is a very simple recursive descent parser with 1 token look-ahead
        // The typespec language is very simple and doesn't need anything more
        var token = tokenizer.Peek();
        TypeSpec? type = null;
        List<TypeSpecAttribute> attrs = new();
        var inout = false;
        var isAny = false;
        string? typeLabel = null;
        var throwsClosure = false;
        var asyncClosure = false;
        var expectClosure = false;

        // Prefix

        // parse any attributes
        if (token.Kind == TypeTokenKind.At)
        {
            attrs = ParseAttributes();
            token = tokenizer.Peek();
        }

        // looks like it's inout, consume and continue
        if (token.Kind == TypeTokenKind.TypeName && token.Value == "inout")
        {
            inout = true;
            tokenizer.Next();
            token = tokenizer.Peek();
        }

        // label, consume and continue
        // NOTE: Label must be checked BEFORE 'any' because in "label: any Type"
        // we need to consume the label first, then recognize 'any' as the keyword
        if (token.Kind == TypeTokenKind.TypeLabel)
        {
            typeLabel = token.Value;
            tokenizer.Next();
            token = tokenizer.Peek();
        }

        // any, consume and continue
        if (token.Kind == TypeTokenKind.TypeName && token.Value == "any")
        {
            isAny = true;
            tokenizer.Next();
            token = tokenizer.Peek();
        }

        // meat of the type

        if (token.Kind == TypeTokenKind.LeftParenthesis)
        { // tuple
            tokenizer.Next();
            TupleTypeSpec tuple = ParseTuple();
            type = tuple.Elements.Count == 1 ? tuple.Elements[0] : tuple;
            // When unwrapping a single-element tuple, preserve the inner type's properties
            // by merging them with any prefix modifiers we parsed before the tuple
            typeLabel = type.TypeLabel ?? typeLabel;
            isAny = type.IsAny || isAny;
            inout = type.IsInOut || inout;
            type.TypeLabel = null;
        }
        else if (token.Kind == TypeTokenKind.TypeName)
        { // name
            tokenizer.Next();
            // Module-alias normalization (e.g. legacy ObjectiveC.* -> Foundation.*) is a named,
            // testable concern rather than an inline rewrite buried in the grammar. See
            // SwiftModuleAliases for the rationale and the longer-term home (type resolver, Finding 10).
            var tokenValue = SwiftModuleAliases.NormalizeTypeName(token.Value);
            if (tokenValue == "Swift.Void")
                // Fresh instance, not the shared TupleTypeSpec.Empty singleton: this `type` receives
                // a per-occurrence `TypeLabel`/`IsInOut`/`IsAny` below, and a labeled void element
                // (`first: ()`) would otherwise write its label onto the global singleton, corrupting
                // every empty-tuple rendering in the process.
                type = new TupleTypeSpec();
            else if (tokenValue == "Any")
                // "Any" is Swift's existential type with zero protocols
                // Represent it as an empty ProtocolListTypeSpec
                type = new ProtocolListTypeSpec();
            else
                type = new NamedTypeSpec(tokenValue);
        }
        else if (token.Kind == TypeTokenKind.LeftBracket)
        { // array
            tokenizer.Next();
            type = ParseArrayOrDictionary();
        }
        else
        { // illegal
            throw new TypeSpecParseException($"Unexpected token {token.Value}.");
        }

        if (tokenizer.NextIs("async"))
        {
            tokenizer.Next();
            asyncClosure = true;
            expectClosure = true;
        }

        if (tokenizer.NextIs("throws"))
        {
            tokenizer.Next();
            throwsClosure = true;
            expectClosure = true;
        }

        if (tokenizer.Peek().Kind == TypeTokenKind.Arrow)
        {
            tokenizer.Next();
            type = ParseClosure(type, throwsClosure, asyncClosure);
            expectClosure = false;
            throwsClosure = false;
            asyncClosure = false;
        }
        else if (expectClosure)
        {
            var errorCase = asyncClosure && throwsClosure ? "'async throws'" : asyncClosure ? "'async'" : "'throws'";
            throw new TypeSpecParseException($"Unexpected token {tokenizer.Peek().Value} after {errorCase} in a closure.");
        }
        else if (tokenizer.Peek().Kind == TypeTokenKind.LeftAngle)
        {
            tokenizer.Next();
            type = Genericize(type);
        }

        // Member-type chain (type.type[.type…]). Each segment is only a name with optional generic
        // arguments; postfix operators (`?`, `!`, `&`, `->`) are parsed once, below, so they apply
        // to the whole chain — `AsyncStream<T>.Continuation?` is an Optional of the member type,
        // not an AsyncStream whose inner segment is optional.
        if (tokenizer.Peek().Kind == TypeTokenKind.Period)
        {
            var currType = type as NamedTypeSpec;
            if (currType is null)
                throw new TypeSpecParseException($"In parsing an inner type (type.type), first element is a {type.Kind} instead of a NamedTypeSpec.");
            while (tokenizer.Peek().Kind == TypeTokenKind.Period)
            {
                tokenizer.Next();
                var segmentToken = tokenizer.Peek();
                if (segmentToken.Kind != TypeTokenKind.TypeName)
                    throw new TypeSpecParseException($"In parsing an inner type (type.type), expected a name but got {segmentToken.Value}.");
                tokenizer.Next();
                // The tokenizer reads a dotted run (`Op.Options`) as one name. Behind a generic base
                // every component is a member type, never a module, so each gets its own link:
                // a combined segment reads as `Module.Name` to every renderer that strips a module
                // prefix, and `Box<T>.Op.Options` would render as `Box<T>.Options`.
                var components = segmentToken.Value.Split('.');
                for (var i = 0; i < components.Length - 1; i++)
                {
                    var link = new NamedTypeSpec(components[i]);
                    currType.InnerType = link;
                    currType = link;
                }
                var segment = new NamedTypeSpec(components.Length > 1
                    ? components[^1]
                    : SwiftModuleAliases.NormalizeTypeName(segmentToken.Value));
                if (tokenizer.Peek().Kind == TypeTokenKind.LeftAngle)
                {
                    tokenizer.Next();
                    Genericize(segment);
                }
                currType.InnerType = segment;
                currType = segment;
            }
        }

        // Postfix

        if (tokenizer.Peek().Kind == TypeTokenKind.Ampersand)
        {
            if (type is NamedTypeSpec ns)
            {
                type = ParseProtocolList(ns);
            }
            else
            {
                throw new TypeSpecParseException($"In parsing a protocol list type, expected a NamedTypeSpec but got a {type.GetType().Name}");
            }
        }

        // this handles arbitrary nested optionals (eg, Int?????????)
        while (tokenizer.Peek().Kind == TypeTokenKind.QuestionMark)
        {
            tokenizer.Next();
            // When wrapping with Optional, apply any current isAny to the inner type first,
            // then reset isAny because Optional itself is not an existential
            type.IsAny = isAny;
            isAny = false;
            type = WrapAsBoundGeneric(type, "Swift.Optional");
        }

        if (tokenizer.Peek().Kind == TypeTokenKind.ExclamationPoint)
        {
            tokenizer.Next();
            // An implicitly unwrapped optional is Swift.Optional: the same type, layout and
            // projection. The `!` spelling survives only as a marker, for the one place it matters
            // (a witness signature, where Swift rejects `T?` for a `T!` requirement).
            type.IsAny = isAny;
            isAny = false;
            type = WrapAsBoundGeneric(type, "Swift.Optional");
            type.IsImplicitlyUnwrappedOptional = true;
        }

        type.IsInOut = inout;
        type.IsAny = isAny;
        type.TypeLabel = typeLabel;

        if (type != null && attrs != null)
        {
            type.Attributes.AddRange(attrs);
        }

        return type;
    }

    /// <summary>
    /// Parse the attributes that might be present in a TypeSpec
    /// </summary>
    List<TypeSpecAttribute> ParseAttributes()
    {
        // An attribute is
        // @name
        // or
        // @name [ parameters ]
        // The spec says that it could be ( parameters ), [ parameters ], or { parameters }
        // but the reflection code should make certain that it's [ parameters ].
        List<TypeSpecAttribute> attrs = new List<TypeSpecAttribute>();
        while (true)
        {
            if (tokenizer.Peek().Kind != TypeTokenKind.At)
            {
                return attrs;
            }
            tokenizer.Next();
            if (tokenizer.Peek().Kind != TypeTokenKind.TypeName)
            {
                throw new TypeSpecParseException($"Unexpected token {tokenizer.Peek().Value}, expected a name while parsing an attribute.");
            }
            string name = tokenizer.Next().Value;
            TypeSpecAttribute attr = new TypeSpecAttribute(name);
            if (tokenizer.Peek().Kind == TypeTokenKind.LeftBracket)
            {
                tokenizer.Next();
                ParseAttributeParameters(attr.Parameters);
            }
            attrs.Add(attr);
        }
    }

    /// <summary>
    /// Parses a comma separated list of parameters ending with a right bracket
    /// </summary>
    void ParseAttributeParameters(List<string> parameters)
    {
        // Attribute parameters are funny
        // The contents between the brackets vary.
        // They may be comma separated. They may not.
        // Therefore this code is likely to break, but since I'm responsible for
        // generating the text of the attributes parsed here, I can try to ensure
        // that it will always fit the pattern.
        while (true)
        {
            if (tokenizer.Peek().Kind == TypeTokenKind.RightBracket)
            {
                tokenizer.Next();
                return;
            }
            var value = tokenizer.Next();
            if (value.Kind != TypeTokenKind.TypeName)
            {
                throw new TypeSpecParseException($"Unexpected token {value.Value} while parsing attribute parameter.");
            }
            parameters.Add(value.Value);
            if (tokenizer.Peek().Kind == TypeTokenKind.Comma)
            {
                tokenizer.Next();
            }
        }
    }

    /// <summary>
    /// Parse a protocol list of the form name &amp; name [&amp; name]*
    /// <summary>
    TypeSpec ParseProtocolList(NamedTypeSpec first)
    {
        var protocols = new List<NamedTypeSpec>();
        protocols.Add(first);
        while (true)
        {
            if (tokenizer.Peek().Kind != TypeTokenKind.Ampersand)
                break;
            tokenizer.Next();
            var nextName = tokenizer.Next();
            if (nextName.Kind != TypeTokenKind.TypeName)
                throw new TypeSpecParseException($"Unexpected token '{nextName.Value}' with kind {nextName.Kind} while parsing a protocol list");
            protocols.Add(new NamedTypeSpec(nextName.Value));
        }
        return new ProtocolListTypeSpec(protocols);
    }

    /// <summary>
    /// Parses a comman separated list of tokens with the specified terminating token.
    /// Used for parsing generics and tuples.
    /// </summary>
    void ConsumeList(List<TypeSpec> elements, TypeTokenKind terminator, string typeImParsing)
    {
        while (true)
        {
            if (tokenizer.Peek().Kind == terminator)
            {
                tokenizer.Next();
                return;
            }
            var next = Parse();
            if (next is null)
                throw new TypeSpecParseException($"Unexpected end while parsing a {typeImParsing}");
            elements.Add(next);
            if (tokenizer.Peek().Kind == TypeTokenKind.Comma)
            {
                tokenizer.Next();
            }
        }
    }

    /// <summary>
    /// Given an existing TypeSpec, add generic parameters to it
    /// </summary>
    TypeSpec Genericize(TypeSpec type)
    {
        ConsumeList(type.GenericParameters, TypeTokenKind.RightAngle, "generic parameter list");
        return type;
    }

    /// <summary>
    /// Given an existing TypeSpec type, create a new NamedTypeSpec with name
    /// and type as the generic parameter, e.g. name&lt;type&rt;
    /// </summary>
    NamedTypeSpec WrapAsBoundGeneric(TypeSpec type, string name)
    {
        var result = new NamedTypeSpec(name);
        result.GenericParameters.Add(type);
        return result;
    }

    /// <summary>
    /// Parse a tuple and return it
    /// </summary>
    TupleTypeSpec ParseTuple()
    {
        TupleTypeSpec tuple = new TupleTypeSpec();
        ConsumeList(tuple.Elements, TypeTokenKind.RightParenthesis, "tuple");
        return tuple;
    }

    /// <summary>
    /// Parse an array or dictionary.
    /// An array is in the form [ TypeSpec ] and a dictionary is in the form [ TypeSpec : TypeSpec ]
    /// </summary>
    NamedTypeSpec ParseArrayOrDictionary()
    {
        var keyType = Parse();
        TypeSpec? valueType = null;
        if (keyType is null)
            throw new TypeSpecParseException("Unexpected end while parsing an array or dictionary.");
        if (tokenizer.Peek().Kind == TypeTokenKind.Colon)
        {
            tokenizer.Next();
            valueType = Parse();
            if (valueType is null)
                throw new TypeSpecParseException("Unexpected end while parsing a dictionary value type.");
        }
        else if (tokenizer.Peek().Kind != TypeTokenKind.RightBracket)
            throw new TypeSpecParseException("Expected a right bracket after an array or dictionary.");

        tokenizer.Next();

        if (valueType is null)
        {
            return WrapAsBoundGeneric(keyType, "Swift.Array");
        }
        else
        {
            var dictionary = new NamedTypeSpec("Swift.Dictionary");
            dictionary.GenericParameters.Add(keyType);
            dictionary.GenericParameters.Add(valueType);
            return dictionary;
        }
    }

    /// <summary>
    /// Parses a closure with the argument list and arrow already consumed already parsed.
    /// </summary>
    ClosureTypeSpec ParseClosure(TypeSpec arg, bool throws, bool isAsync)
    {
        var returnType = Parse();
        if (returnType is null)
            throw new TypeSpecParseException("Unexpected end while parsing a closure.");
        var closure = new ClosureTypeSpec();
        closure.Arguments = arg;
        closure.ReturnType = returnType;
        closure.Throws = throws;
        closure.IsAsync = isAsync;
        return closure;
    }

    /// <summary>
    /// Canonical, EOF-strict entry point: parses a string representing a Swift type
    /// specification into a <see cref="TypeSpec"/> and requires that the <em>entire</em> string
    /// is a single type. If a complete type is followed by any trailing tokens (e.g.
    /// <c>"Int garbage"</c>), this throws <see cref="TypeSpecParseException"/> rather than
    /// silently returning the leading prefix. Throws <see cref="TypeSpecParseException"/> on any
    /// parse error.
    ///
    /// Callers that intentionally parse a type out of the <em>start</em> of a larger string must
    /// use <see cref="ParsePrefix(string)"/> explicitly — strictness is the default so that an
    /// accidental trailing tail (a malformed input, an un-stripped modifier) becomes an
    /// observable failure instead of a wrong-type-emitted-silently bug.
    /// </summary>
    public static TypeSpec? Parse(string typeName)
    {
        TypeSpecParser parser = new TypeSpecParser(new StringReader(typeName));
        var result = parser.Parse();

        // EOF check belongs ONLY here, at the top-level entry — the recursive Parse() legitimately
        // returns at nested terminators (',', ')', '>', ']'), which are not Done. After a complete
        // top-level type the next token must be Done; anything else is trailing garbage.
        var trailing = parser.tokenizer.Peek();
        if (trailing.Kind != TypeTokenKind.Done)
        {
            throw new TypeSpecParseException(
                $"Unexpected trailing token '{trailing.Value}' after a complete type while parsing \"{typeName}\". " +
                $"If a leading-prefix parse is intended, call {nameof(ParsePrefix)} instead.");
        }
        return result;
    }

    /// <summary>
    /// Non-strict variant of <see cref="Parse(string)"/>: parses a Swift type from the start of
    /// the string and ignores any trailing tokens. This preserves the historical lenient
    /// behavior for the few callers that legitimately parse a type prefix out of a larger string.
    /// Throws <see cref="TypeSpecParseException"/> on a parse error within the prefix.
    /// </summary>
    public static TypeSpec? ParsePrefix(string typeName)
    {
        TypeSpecParser parser = new TypeSpecParser(new StringReader(typeName));
        return parser.Parse();
    }
}
