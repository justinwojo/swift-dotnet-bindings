// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import SwiftSyntax

/// Resolves the `@MainActor` / `@Sendable` attributes a parameter's closure type carries through
/// a typealias. A parameter spelled `@escaping Module.CompletionBlock`, where
/// `typealias CompletionBlock = @MainActor @Sendable (T) -> Void`, has no attribute in its own
/// text, but the ABI descriptor desugars the alias and drops the attributes, so without this the
/// closure-attribute fact is silently empty and a synthesized protocol witness declares a plain
/// closure the conformance checker rejects.
///
/// Aliases are indexed by simple name with the chain of enclosing type/extension names, since a
/// reference may be module-qualified (`Module.Block`), scope-qualified (`Outer.Block`), or
/// relative (`Block` inside `Outer`). A reference that matches aliases with different attribute
/// sets is ambiguous and resolves to no attributes rather than a guess.
///
/// The same index desugars an overload's parameter types for its signature-keyed facts
/// (`desugared(_:moduleName:)`).
struct ClosureTypeAliasIndex {
    private struct Entry {
        let path: [String]
        let target: TypeSyntax
        /// The alias's own generic parameters (`typealias Items<T> = [T]`), empty for most.
        let genericParameters: [String]
        /// The generic parameters of each declaration in `path` before the alias's own name, nil
        /// where the declaration is an extension (whose type's parameters it does not spell).
        let ownerGenericParameters: [[String]?]
        /// Declared inside an extension, whose path starts with the extended type as the
        /// extension spells it (`Module.Host`).
        let declaredInExtension: Bool
    }

    private var entries: [String: [Entry]] = [:]

    static let closureAttributeNames: Set<String> = ["MainActor", "Sendable"]

    static func build(_ tree: SourceFileSyntax) -> ClosureTypeAliasIndex {
        let collector = Collector(viewMode: .sourceAccurate)
        collector.walk(tree)
        var index = ClosureTypeAliasIndex()
        for alias in collector.aliases {
            guard let name = alias.path.last else { continue }
            index.entries[name, default: []].append(Entry(
                path: alias.path, target: alias.target, genericParameters: alias.genericParameters,
                ownerGenericParameters: alias.ownerGenericParameters,
                declaredInExtension: alias.declaredInExtension))
        }
        return index
    }

    /// The closure attributes of `type` found by following typealiases, in first-seen order.
    /// Returns an empty list when `type` does not name an attributed closure alias.
    func attributes(of type: TypeSyntax) -> [String] {
        return resolve(type, depth: 0)
    }

    private func resolve(_ type: TypeSyntax, depth: Int) -> [String] {
        // Alias chains are short in practice; the bound only guards a self-referential cycle.
        guard depth < 8 else { return [] }

        if let attributed = type.as(AttributedTypeSyntax.self) {
            var attrs: [String] = []
            for element in attributed.attributes {
                guard let attribute = element.as(AttributeSyntax.self) else { continue }
                let fullName = attribute.attributeName.dottedDescription
                let name = fullName.split(separator: ".").last.map(String.init) ?? fullName
                if Self.closureAttributeNames.contains(name), !attrs.contains(name) {
                    attrs.append(name)
                }
            }
            if attributed.baseType.is(FunctionTypeSyntax.self) {
                return attrs
            }
            // `@escaping Alias`: the attributes live on the alias's own function type.
            for name in resolve(attributed.baseType, depth: depth) where !attrs.contains(name) {
                attrs.append(name)
            }
            return attrs
        }
        if let optional = type.as(OptionalTypeSyntax.self) {
            return resolve(optional.wrappedType, depth: depth)
        }
        if let iuo = type.as(ImplicitlyUnwrappedOptionalTypeSyntax.self) {
            return resolve(iuo.wrappedType, depth: depth)
        }
        if let tuple = type.as(TupleTypeSyntax.self), tuple.elements.count == 1,
           let only = tuple.elements.first, only.firstName == nil, only.ellipsis == nil {
            return resolve(only.type, depth: depth)
        }
        guard let reference = Self.dottedName(type) else { return [] }
        guard let candidates = entries[reference.last!] else { return [] }

        var resolved: [String]? = nil
        // A generic alias needs its arguments substituted before its attributes mean anything at
        // a use site, and a reference to one is never a plain dotted name anyway.
        for entry in candidates where entry.genericParameters.isEmpty && Self.refersTo(reference, entry.path) {
            let attrs = resolve(entry.target, depth: depth + 1)
            if let previous = resolved, previous != attrs {
                return []
            }
            resolved = attrs
        }
        return resolved ?? []
    }

    /// `type` with every typealias this interface declares replaced by the type it names, or nil
    /// when `type` names none. An overload's per-parameter facts are keyed by its parameter types
    /// (`Box.set(to:)|UIImageView`), and the ABI descriptor of a module compiled from source prints
    /// each parameter desugared, so a parameter spelled through an alias
    /// (`Kit.ImageViewAlias`) is keyed here as the ABI prints it as well as it is written.
    ///
    /// Only a reference spelled as the interface prints one is followed: the module name then
    /// the alias's full declaration path (`Kit.Outer.Alias`), or, for an alias declared in an
    /// extension, the extended type as the extension spells it then the alias
    /// (`Kit.Host.Alias`, `Foundation.Date.Alias`). Interfaces qualify every type reference, so a
    /// shorter spelling is a generic parameter or another module's type rather than a relative
    /// use of an alias. A generic alias is followed with its arguments put in place of its
    /// parameters (`Kit.Items<Swift.Int32>` for `typealias Items<T> = [T]` is
    /// `[Swift.Int32]`), as are the arguments a generic owner is spelled with
    /// (`Kit.Host<Swift.Int32>.Values`), and a name two aliases share with different targets is
    /// left as written.
    func desugared(_ type: TypeSyntax, moduleName: String?) -> TypeSyntax? {
        guard let moduleName, !entries.isEmpty else { return nil }
        let expander = AliasExpander(index: self, moduleName: moduleName)
        let rewritten = expander.rewrite(Syntax(type))
        guard expander.replaced else { return nil }
        return rewritten.as(TypeSyntax.self)
    }

    /// One component of a qualified type reference and the generic arguments it is spelled with.
    fileprivate typealias ReferenceComponent = (name: String, arguments: [TypeSyntax])

    /// The single target of the alias `reference` names under the module `moduleName`, with the
    /// reference's generic arguments in place of the parameters they bind: the alias's own, and
    /// each generic owner's the reference spells; nil when it names none, or several that
    /// disagree, or spells arguments for an owner whose parameters are not known.
    fileprivate func aliasTarget(of reference: [ReferenceComponent], moduleName: String) -> TypeSyntax? {
        let names = reference.map(\.name)
        guard names.count >= 2, let candidates = entries[names.last!] else { return nil }
        let arguments = reference.last!.arguments
        var match: (entry: Entry, owners: ArraySlice<ReferenceComponent>)? = nil
        for entry in candidates where entry.genericParameters.count == arguments.count {
            let owners: ArraySlice<ReferenceComponent>
            if names[0] == moduleName && entry.path == Array(names.dropFirst()) {
                owners = reference.dropFirst().dropLast()
            } else if entry.declaredInExtension && entry.path == names {
                owners = reference.dropLast()
            } else {
                continue
            }
            if let previous = match?.entry,
               previous.target.trimmedDescription != entry.target.trimmedDescription
                || previous.genericParameters != entry.genericParameters
                || previous.ownerGenericParameters != entry.ownerGenericParameters {
                return nil
            }
            match = (entry, owners)
        }
        guard let (entry, owners) = match else { return nil }
        var substitution: [String: TypeSyntax] = [:]
        for (parameters, owner) in zip(entry.ownerGenericParameters, owners) where !owner.arguments.isEmpty {
            // An extension does not restate its type's parameters, so an alias declared in one
            // substitutes only its own: a target naming the owner's parameter keeps that name,
            // and its key then matches no signature the ABI prints.
            guard let parameters else { continue }
            guard parameters.count == owner.arguments.count else { return nil }
            for (parameter, argument) in zip(parameters, owner.arguments) {
                substitution[parameter] = argument
            }
        }
        // The alias's own parameters shadow an owner's of the same name.
        for (parameter, argument) in zip(entry.genericParameters, arguments) {
            substitution[parameter] = argument
        }
        guard !substitution.isEmpty else { return entry.target }
        return GenericParameterSubstituter(substitution).rewrite(Syntax(entry.target)).as(TypeSyntax.self)
    }

    /// The components of a qualified reference that may name an alias, each with the generic
    /// arguments it is spelled with: `Kit.Host<Swift.Int32>.Items<Swift.Bool>` is
    /// `[(Kit, []), (Host, [Swift.Int32]), (Items, [Swift.Bool])]`; nil for any other type.
    fileprivate static func aliasReference(_ type: TypeSyntax) -> [ReferenceComponent]? {
        if let identifier = type.as(IdentifierTypeSyntax.self) {
            let arguments = identifier.genericArgumentClause.flatMap(typeArguments)
            if identifier.genericArgumentClause != nil && arguments == nil { return nil }
            let component = (name: identifier.name.text, arguments: arguments ?? [])
            return identifier.moduleSelector.map { [($0.moduleName.text, []), component] } ?? [component]
        }
        if let member = type.as(MemberTypeSyntax.self), let base = aliasReference(member.baseType) {
            let arguments = member.genericArgumentClause.flatMap(typeArguments)
            if member.genericArgumentClause != nil && arguments == nil { return nil }
            return base + [(name: member.name.text, arguments: arguments ?? [])]
        }
        return nil
    }

    private static func typeArguments(_ clause: GenericArgumentClauseSyntax) -> [TypeSyntax]? {
        var types: [TypeSyntax] = []
        for argument in clause.arguments {
            guard case .type(let type) = argument.argument else { return nil }
            types.append(type)
        }
        return types
    }

    /// `A.B.C` for an identifier or member type without generic arguments; nil otherwise.
    fileprivate static func dottedName(_ type: TypeSyntax) -> [String]? {
        if let identifier = type.as(IdentifierTypeSyntax.self) {
            guard identifier.genericArgumentClause == nil else { return nil }
            if let selector = identifier.moduleSelector {
                return [selector.moduleName.text, identifier.name.text]
            }
            return [identifier.name.text]
        }
        if let member = type.as(MemberTypeSyntax.self) {
            guard member.genericArgumentClause == nil,
                  let base = dottedName(member.baseType) else { return nil }
            return base + [member.name.text]
        }
        return nil
    }

    /// True when `reference` names the alias declared at `path`: the path ends with the reference
    /// (scope-qualified or relative), or the reference is the path under one leading module name.
    private static func refersTo(_ reference: [String], _ path: [String]) -> Bool {
        if path.count >= reference.count, Array(path.suffix(reference.count)) == reference {
            return true
        }
        return reference.count == path.count + 1 && Array(reference.dropFirst()) == path
    }

    private final class Collector: SyntaxVisitor {
        var aliases: [(path: [String], target: TypeSyntax, genericParameters: [String],
                       ownerGenericParameters: [[String]?], declaredInExtension: Bool)] = []

        override func visit(_ node: TypeAliasDeclSyntax) -> SyntaxVisitorContinueKind {
            let (owners, declaredInExtension) = Self.enclosingDeclarations(of: Syntax(node))
            let genericParameters = node.genericParameterClause?.parameters.map { $0.name.text } ?? []
            aliases.append((owners.map(\.name) + [node.name.text], node.initializer.value, genericParameters,
                            owners.map(\.genericParameters), declaredInExtension))
            return .skipChildren
        }

        /// The names of the declarations enclosing `node`, outermost first, each with its generic
        /// parameters (nil for the names an extension spells), and whether the outermost is an
        /// extension.
        private static func enclosingDeclarations(of node: Syntax) -> ([(name: String, genericParameters: [String]?)], Bool) {
            var owners: [(name: String, genericParameters: [String]?)] = []
            var outermostIsExtension = false
            var current = node.parent
            while let decl = current {
                var owner: (name: String, clause: GenericParameterClauseSyntax?)? = nil
                if let d = decl.as(ClassDeclSyntax.self) { owner = (d.name.text, d.genericParameterClause) }
                else if let d = decl.as(StructDeclSyntax.self) { owner = (d.name.text, d.genericParameterClause) }
                else if let d = decl.as(EnumDeclSyntax.self) { owner = (d.name.text, d.genericParameterClause) }
                else if let d = decl.as(ActorDeclSyntax.self) { owner = (d.name.text, d.genericParameterClause) }
                else if let d = decl.as(ProtocolDeclSyntax.self) { owner = (d.name.text, nil) }
                else if let d = decl.as(ExtensionDeclSyntax.self) {
                    // `extension Module.Outer.Inner` — the leading module name, if any, is
                    // tolerated by `refersTo` the same way a module-qualified reference is.
                    owners.append(contentsOf: d.extendedType.dottedDescription
                        .split(separator: ".").map { (name: String($0), genericParameters: nil) }.reversed())
                    outermostIsExtension = true
                }
                if let owner {
                    owners.append((owner.name, owner.clause?.parameters.map { $0.name.text } ?? []))
                    outermostIsExtension = false
                }
                current = decl.parent
            }
            return (owners.reversed(), outermostIsExtension)
        }
    }
}

/// Replaces each typealias reference in a type with the alias's target, following an alias whose
/// target names another one. `replaced` records whether any reference was followed.
private final class AliasExpander: SyntaxRewriter {
    private let index: ClosureTypeAliasIndex
    private let moduleName: String
    private var depth = 0
    private(set) var replaced = false

    init(index: ClosureTypeAliasIndex, moduleName: String) {
        self.index = index
        self.moduleName = moduleName
        super.init(viewMode: .sourceAccurate)
    }

    override func visit(_ node: IdentifierTypeSyntax) -> TypeSyntax {
        expand(TypeSyntax(node)) ?? super.visit(node)
    }

    override func visit(_ node: MemberTypeSyntax) -> TypeSyntax {
        expand(TypeSyntax(node)) ?? super.visit(node)
    }

    private func expand(_ type: TypeSyntax) -> TypeSyntax? {
        // Alias chains are short in practice; the bound only guards a self-referential cycle.
        guard depth < 8,
              let reference = ClosureTypeAliasIndex.aliasReference(type),
              let target = index.aliasTarget(of: reference, moduleName: moduleName) else { return nil }
        replaced = true
        depth += 1
        defer { depth -= 1 }
        let expanded = rewrite(Syntax(target)).as(TypeSyntax.self) ?? target
        return parenthesized(expanded, inPlaceOf: type)
    }
}

/// `replacement`, put where `original` stood, in parentheses when it is a function type or
/// another type that does not bind tighter than the postfix around it: an alias of `() -> T`
/// in `Alias?` is `(() -> T)?`, not `() -> T?`.
private func parenthesized(_ replacement: TypeSyntax, inPlaceOf original: TypeSyntax) -> TypeSyntax {
    let postfixed = original.parent.map {
        $0.is(OptionalTypeSyntax.self) || $0.is(ImplicitlyUnwrappedOptionalTypeSyntax.self)
            || $0.is(MetatypeTypeSyntax.self)
    } ?? false
    let binds = replacement.is(IdentifierTypeSyntax.self) || replacement.is(MemberTypeSyntax.self)
        || replacement.is(ArrayTypeSyntax.self) || replacement.is(DictionaryTypeSyntax.self)
        || replacement.is(TupleTypeSyntax.self) || replacement.is(OptionalTypeSyntax.self)
        || replacement.is(ImplicitlyUnwrappedOptionalTypeSyntax.self) || replacement.is(MetatypeTypeSyntax.self)
    let placed = postfixed && !binds
        ? TypeSyntax(TupleTypeSyntax(elements: [TupleTypeElementSyntax(type: replacement.trimmed)]))
        : replacement
    return placed.with(\.leadingTrivia, original.leadingTrivia).with(\.trailingTrivia, original.trailingTrivia)
}

/// Puts each generic argument of a generic typealias in the place of the parameter it binds.
/// A parameter is a bare identifier in the alias's target; a type of the same name reached
/// through a qualifier is another type.
private final class GenericParameterSubstituter: SyntaxRewriter {
    private let substitution: [String: TypeSyntax]

    init(_ substitution: [String: TypeSyntax]) {
        self.substitution = substitution
        super.init(viewMode: .sourceAccurate)
    }

    override func visit(_ node: IdentifierTypeSyntax) -> TypeSyntax {
        guard node.genericArgumentClause == nil, node.moduleSelector == nil,
              let argument = substitution[node.name.text] else { return super.visit(node) }
        return parenthesized(argument, inPlaceOf: TypeSyntax(node))
    }
}
