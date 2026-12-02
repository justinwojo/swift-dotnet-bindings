// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.IO;
using System.Linq;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The register schema of a direct (<c>CallConvSwift</c>) closure callback's arguments.
///
/// Swift hands a LOADABLE closure argument to the callback by value — the value is exploded into
/// scalar leaves that arrive in registers — while an address-only argument arrives as a pointer.
/// The trampoline used to declare every non-blittable argument as one <c>void*</c> and read it as
/// the value's ADDRESS, which is right only where the register already holds a pointer. For an
/// array, a string or a <c>Result</c> it dereferenced the value's first word, which compiles and
/// then reads unrelated memory.
///
/// These tests pin the classification (which shapes are exploded, how many registers each occupies,
/// which stay indirect, which are refused), the emitted trampoline that follows from it, and the
/// fail-closed skip for a loadable shape whose explosion is not modelled.
/// </summary>
public class ClosureEmitterDirectArgAbiTests
{
    #region Argument classification

    [Theory]
    // One refcounted buffer pointer passed by value and marshalled from the parameter's address.
    [InlineData("Swift.Array<Swift.Double>", 1, "", null)]
    // A null buffer encodes nil.
    [InlineData("Swift.Optional<Swift.Array<Swift.Double>>", 1, "", null)]
    // The String value occupies two words.
    [InlineData("Swift.String", 2, null, 16)]
    // The second word distinguishes all-zero nil from empty.
    [InlineData("Swift.Optional<Swift.String>", 2, null, null)]
    // One payload word and a tag.
    [InlineData("Swift.Result<Swift.Optional<TestModule.Loader>, any Swift.Error>", 2, "byte", null)]
    // Two payload words and a tag.
    [InlineData("Swift.Result<Swift.String, any Swift.Error>", 3, "void*,byte", null)]
    // A full-width integer leaves no spare bits for a tag.
    [InlineData("Swift.Optional<Swift.Int>", 2, "byte", null)]
    // Enum lowering sends the Double payload in an integer register.
    [InlineData("Swift.Optional<Swift.Double>", 2, "byte", null)]
    // The elements are marshalled from the buffer, outside the register ABI.
    [InlineData("Swift.Array<TestModule.Mode>", 1, "", null)]
    public void ClassifyDirectClosureArg_ExplodesTheValueIntoRegisterWords(
        string type, int words, string extraWordTypes, int? bufferBytes)
    {
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(TypeSpecParser.Parse(type)!);

        Assert.Equal(DirectClosureArgAbi.ExplodedWords, lowering.Abi);
        Assert.Equal(words, lowering.WordCount);
        if (extraWordTypes is not null)
            Assert.Equal(extraWordTypes, string.Join(",", lowering.ExtraWordTypes));
        if (bufferBytes is int bytes)
            Assert.Equal(bytes, lowering.BufferBytes);
    }

    [Theory]
    // An address-only existential makes the Result indirect.
    [InlineData("Swift.Result<Swift.Optional<any Swift.Any>, any Swift.Error>")]
    // The resilient struct's layout is hidden from the caller.
    [InlineData("TestModule.Settings")]
    // Optional preserves the address-only Result.
    [InlineData("Swift.Optional<Swift.Result<TestModule.Settings, any Swift.Error>>")]
    // Address-only layout propagates through both Optional layers.
    [InlineData("Swift.Optional<Swift.Optional<TestModule.Settings>>")]
    // A resilient payload enum crosses by address.
    [InlineData("TestModule.Phase")]
    // Result inherits the indirect layout of its resilient success payload.
    [InlineData("Swift.Result<TestModule.Phase, any Swift.Error>")]
    // Indirection propagates through both Results.
    [InlineData("Swift.Result<Swift.Result<TestModule.Settings, any Swift.Error>, any Swift.Error>")]
    // Optional preserves the indirect layout of the resilient payload enum.
    [InlineData("Swift.Optional<TestModule.Phase>")]
    public void ClassifyDirectClosureArg_AddressOnlyValuesStayIndirect(string type)
    {
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(TypeSpecParser.Parse(type)!);

        Assert.Equal(DirectClosureArgAbi.Indirect, lowering.Abi);
    }

    [Fact]
    public void ClassifyDirectClosureArg_Class_IsReferenceWord()
    {
        // The register already contains the object pointer.
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(new NamedTypeSpec("TestModule.Loader"));

        Assert.Equal(DirectClosureArgAbi.ReferenceWord, lowering.Abi);
    }

    [Theory]
    // Swift passes a class-bound existential as two registers (instance, witness table), but the
    // lane declares the five-word opaque container, which the callback receives by address.
    [InlineData("any TestModule.Shape")]
    // The Optional is the same two words with a zero instance for nil, not an address.
    [InlineData("Swift.Optional<any TestModule.Shape>")]
    // The success payload is the same two-word pair, so the Result is loadable, not address-only.
    [InlineData("Swift.Result<any TestModule.Shape, any Swift.Error>")]
    public void ClassifyDirectClosureArg_ClassBoundExistential_IsRefused(string type)
    {
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(TypeSpecParser.Parse(type)!);

        Assert.Equal(DirectClosureArgAbi.Unmodelled, lowering.Abi);
        Assert.Contains("TestModule.Shape", lowering.Shape);
    }

    [Fact]
    public void ClassifyDirectClosureArg_OpaqueExistential_PassesItsContainer()
    {
        // Swift passes an opaque existential by address, and the five-word container the lane
        // declares is passed by reference too, so the two agree.
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(TypeSpecParser.Parse("any TestModule.Encoding")!);

        Assert.Equal(DirectClosureArgAbi.PassThrough, lowering.Abi);
    }

    [Theory]
    // Two Double fields arrive in d0/d1, outside the integer-word model.
    [InlineData("TestModule.Point", "TestModule.Point")]
    // The loadable Optional inherits the unmodelled field split.
    [InlineData("Swift.Optional<TestModule.Point>", null)]
    // A slice uses four registers for buffer, start, count, and owner.
    [InlineData("Swift.ArraySlice<Swift.Double>", null)]
    // The narrow scalar packs its tag into the same register.
    [InlineData("Swift.Optional<Swift.Int32>", "Swift.Int32")]
    // Optional<Bool> occupies one byte.
    [InlineData("Swift.Optional<Swift.Bool>", "Swift.Bool")]
    // The Optional and Result tags must share space in the register image.
    [InlineData("Swift.Optional<Swift.Result<Swift.Int, any Swift.Error>>", null)]
    // A nested Optional widens the existing tag byte.
    [InlineData("Swift.Optional<Swift.Optional<Swift.Int>>", null)]
    // A frozen payload enum's register layout depends on payloads and spare bits.
    [InlineData("TestModule.Outcome", null)]
    // The frozen enum carries a declaration-order tag where the import expects a raw value.
    [InlineData("TestModule.Mode", null)]
    // The resilient enum carries an address where the import expects a raw value.
    [InlineData("TestModule.Stage", null)]
    // The Optional reader still interprets the payload as the raw integer.
    [InlineData("Swift.Optional<TestModule.Stage>", null)]
    // The reconstructed Result would misread the enum tag as a raw value.
    [InlineData("Swift.Result<TestModule.Mode, any Swift.Error>", null)]
    // The tuple retains the enum field's mismatched raw-value carrier.
    [InlineData("(TestModule.Mode, Swift.Int32)", null)]
    // Even primitive tuples map to auto-layout ValueTuple and cannot cross unmanaged.
    [InlineData("(Swift.Int32, Swift.Double)", null)]
    // Optional inherits the frozen payload enum's unmodelled register layout.
    [InlineData("Swift.Optional<TestModule.Outcome>", null)]
    // Optional inherits the unmodelled four-register slice payload.
    [InlineData("Swift.Optional<Swift.ArraySlice<Swift.Double>>", null)]
    // A boxed error is one reference to Swift's error box, not the five-word container the
    // callback would declare (or the address the Optional reader would dereference).
    [InlineData("any Swift.Error", "Swift.Error")]
    [InlineData("Swift.Optional<any Swift.Error>", "Swift.Error")]
    public void ClassifyDirectClosureArg_RefusesShapesWithNoMatchingCarrier(string type, string diagnostic)
    {
        var lowering = new ClosureHandler(CreateTypeDatabase())
            .ClassifyDirectClosureArg(TypeSpecParser.Parse(type)!);

        Assert.Equal(DirectClosureArgAbi.Unmodelled, lowering.Abi);
        if (diagnostic is not null)
            Assert.Contains(diagnostic, lowering.Shape);
    }

    #endregion

    #region Emitted trampoline

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_BoolArgument_ReadsBitZero()
    {
        // On the direct lane Swift passes a Bool argument as an i1, so only bit 0 of the register is
        // defined. Testing the whole byte against zero would read a set upper bit as true.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(new NamedTypeSpec("Swift.Bool"), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "observe", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7observeyyF", useCdecl: false);

        var result = output.ToString();
        Assert.Contains("CallConvSwift", result);
        Assert.Contains("(arg0 & 1) != 0", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_ArrayThenOptionalString_DeclaresTheExtraWord()
    {
        // ([Double], String?) -> Void: the array is one register, the optional string two. The
        // second string word must be a declared parameter — dropping it leaves the callback and
        // the function-pointer type disagreeing on arity, and the delivered value truncated.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), Optional(new NamedTypeSpec("Swift.String")) }),
            TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: false);

        var result = output.ToString();
        Assert.Contains("CallConvSwift", result);
        Assert.Contains("arg1_w1", result);
        // Two-word value: its image is rebuilt in a stack buffer and marshalled from there.
        Assert.Contains("stackalloc byte[16]", result);
        Assert.Contains("new IntPtr(__arg1)", result);
        // One-word value: the parameter's own storage IS the value, so its address is taken
        // directly instead of being dereferenced.
        Assert.Contains("new IntPtr(&arg0)", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_ClassArg_KeepsTheRegisterAsTheAddress()
    {
        // The reference arm must be untouched: the register already holds the object pointer.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(
            new NamedTypeSpec("TestModule.Loader"), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: false);

        var result = output.ToString();
        Assert.DoesNotContain("arg0_w1", result);
        Assert.DoesNotContain("stackalloc byte[", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_OptionalArrayArg_TestsTheWordBeforeMarshalling()
    {
        // Optional<Array> spends the buffer reference's zero as its .none inhabitant, so the
        // absent case arrives as a zero register. Marshalling it unconditionally builds a live
        // wrapper over a null buffer, which the caller reads as "an empty collection was
        // delivered" rather than "nothing was". An empty array is a non-zero shared singleton,
        // so the zero test separates the two.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(Optional(ArrayOfDouble()), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: false);

        var result = output.ToString();
        Assert.Contains("arg0 != null", result);
        Assert.Contains(": null", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_NonOptionalArrayArg_HasNoNoneTest()
    {
        // The positive control: a non-optional array has no .none to test for, and a zero word
        // there would be a bug on the Swift side rather than an absent value.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(ArrayOfDouble(), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: false);

        Assert.DoesNotContain("arg0 != null", output.ToString());
    }

    [Fact]
    public void EmitEscapingClosureCallback_SwiftMode_OptionalIntArg_MarshalsFromTheRebuiltBuffer()
    {
        // (Int?) -> Void. The Optional's memory image is the payload word followed by a tag byte,
        // and on this lane both arrive in registers — so the Optional marshalling must read the
        // rebuilt buffer. Reading the first parameter as an address would dereference the payload's
        // own bits, which for a small Int is an unmapped address and for a large one is a wild read.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(
            Optional(new NamedTypeSpec("Swift.Int")), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: false);

        var result = output.ToString();
        Assert.Contains("arg0_w1", result);
        Assert.Contains("stackalloc byte[16]", result);
        Assert.Contains("MarshalOptionalFromSwift", result);
        Assert.Contains("new IntPtr(__arg0)", result);
        Assert.DoesNotContain("MarshalOptionalFromSwift<nint>(new IntPtr(arg0))", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_CdeclMode_OptionalIntArg_KeepsTheHeapAddress()
    {
        // The counterpart: the @_cdecl adapter allocates the Optional and hands over its address, so
        // there is no extra register and the parameter itself is the address to marshal from.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(
            Optional(new NamedTypeSpec("Swift.Int")), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: true);

        var result = output.ToString();
        Assert.DoesNotContain("arg0_w1", result);
        Assert.DoesNotContain("stackalloc byte[", result);
        Assert.Contains("MarshalOptionalFromSwift", result);
        Assert.Contains("new IntPtr(arg0)", result);
    }

    [Fact]
    public void EmitEscapingClosureCallback_CdeclMode_StringArg_DeclaresNoExtraWord()
    {
        // The @_cdecl lane's Swift-side adapter hands over a pointer it made itself, so the
        // by-value schema does not apply there.
        var closureHandler = new ClosureHandler(CreateTypeDatabase());
        var closureTypeSpec = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.String"), TupleTypeSpec.Empty);

        var output = new StringWriter();
        ClosureEmitter.EmitEscapingClosureCallback(
            new CSharpWriter(output), "deliver", "callback", closureTypeSpec, closureHandler,
            "$s10TestModule7deliveryyF", useCdecl: true);

        var result = output.ToString();
        Assert.Contains("CallConvCdecl", result);
        Assert.DoesNotContain("arg0_w1", result);
        Assert.DoesNotContain("stackalloc byte[", result);
    }

    #endregion

    #region Fail-closed skip

    [Fact]
    public void ShouldSkipMethodEmission_DirectLaneFrozenStructClosureArg_SkipsNamingTheShape()
    {
        // ([Double], Point) -> Void in constructor position: the array keeps the closure off the
        // @convention(c) adapter and off the method-closure bridge (neither claims initializers),
        // so it lands on the direct trampoline — where the frozen struct's explosion is not
        // modelled. Emitting it would COMPILE and then read the wrong registers, so the member is
        // refused instead, which is what makes this a soundness gate rather than a predictor of a
        // compile error.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.Equal(SkipReason.UnsupportedClosure, reason);
        Assert.NotNull(details);
        Assert.Contains("TestModule.Point", details!);
        Assert.Contains("by value in registers", details!);
    }

    [Fact]
    public void ShouldSkipMethodEmission_DirectLaneClosureWithTupleResult_IsSkipped()
    {
        // (Int32) -> (Int32, Int32) handed to Swift: a C function has no tuple return, so the
        // closure misses the @convention(c) adapter and lands on the direct trampoline, whose
        // callback would return a System.ValueTuple. The member is refused instead of emitted.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.Int32"),
            new TupleTypeSpec(new TypeSpec[]
            {
                new NamedTypeSpec("Swift.Int32"),
                new NamedTypeSpec("Swift.Int32"),
            }));
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.Equal(SkipReason.UnsupportedClosure, reason);
        Assert.NotNull(details);
        Assert.Contains("Swift.Int32", details!);
    }

    [Theory]
    // The argument: the callback would read the instance pointer as the container's address.
    [InlineData(true)]
    // The result: Swift expects the pair back in two registers, not written through x8.
    [InlineData(false)]
    public void ShouldSkipMethodEmission_DirectLaneClassBoundExistential_IsSkipped(bool asArgument)
    {
        var typeDatabase = CreateTypeDatabase();
        var shape = TypeSpecParser.Parse("any TestModule.Shape")!;
        var closureSpec = asArgument
            ? new ClosureTypeSpec(new TupleTypeSpec(new[] { shape }), TupleTypeSpec.Empty)
            : new ClosureTypeSpec(new NamedTypeSpec("Swift.Int32"), shape);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.Equal(SkipReason.UnsupportedClosure, reason);
        Assert.NotNull(details);
        Assert.Contains("TestModule.Shape", details!);
        // The refusal names which side the callback cannot carry.
        if (asArgument)
            Assert.Contains("passes 'any TestModule.Shape' by value in registers", details!);
        else
        {
            Assert.Contains("returns 'any TestModule.Shape' from its callback", details!);
            Assert.DoesNotContain("passes", details!);
        }
    }

    [Fact]
    public void ShouldSkipMethodEmission_DirectLaneTupleResult_IsReportedAsTheResult()
    {
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.Int32"),
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("Swift.Int32"), new NamedTypeSpec("Swift.Int32") }));
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));

        MemberEmissionValidator.ShouldSkipMethodEmission(CreateClosureConstructor(closureSpec), typeDatabase, out var details);

        Assert.NotNull(details);
        Assert.StartsWith("Closure parameter returns ", details!);
    }

    [Theory]
    // A nested custom frozen struct crosses the constructor wrapper as a pointer to its bytes, so
    // the wrapper carries the initializer and its closure takes the @convention(c) adapter.
    [InlineData("TestModule.Frame.Origin")]
    // A non-copyable struct named directly crosses as a pointer the wrapper borrows or consumes.
    [InlineData("TestModule.Token")]
    public void ShouldSkipMethodEmission_XCFrameworkCtorWithAWrapperCarriedSibling_IsNotSkipped(string sibling)
    {
        // (Point) -> Void is cdecl-compatible but unmodelled on the direct lane, so a skip here means
        // validation predicted the constructor wrapper would refuse a sibling it actually carries.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = WithParameter(CreateClosureConstructor(closureSpec), "origin", new NamedTypeSpec(sibling));

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.True(reason is null, details);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("TestModule.Frame.Origin")]
    public void ShouldSkipMethodEmission_XCFrameworkCtorWithADebugParameter_IsNotSkipped(string sibling)
    {
        // A #line parameter does not take the initializer off the constructor wrapper, which leaves
        // the parameter to Swift's default and carries the closure on the @convention(c) adapter.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);
        if (sibling != null)
            method = WithParameter(method, "origin", new NamedTypeSpec(sibling));
        method = WithParameter(method, "line", new NamedTypeSpec("Swift.UInt"));
        var signature = new List<ArgumentDecl>(method.CSSignature);
        signature[^1] = signature[^1] with { HasDefaultArg = true };
        method = method with { CSSignature = signature };

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.True(reason is null, details);
    }

    [Theory]
    // The collection keeps the constructor on the wrapper whatever its closures: an optional one the
    // wrapper cannot carry is stripped and passed as nil, so nothing reaches the direct callback.
    [InlineData(true, true, null)]
    // Without a collection nothing strips the closure: it reaches the direct callback.
    [InlineData(false, true, SkipReason.UnsupportedClosure)]
    // A non-optional closure cannot be stripped.
    [InlineData(true, false, SkipReason.UnsupportedClosure)]
    public void ShouldSkipMethodEmission_CtorWithCollectionStripsAnUncarriedOptionalClosure(
        bool withCollection, bool optionalClosure, SkipReason? expected)
    {
        // ((any Shape)?) -> Void: an Optional class-bound existential, which neither the
        // @convention(c) adapter nor the direct callback carries.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { Optional(TypeSpecParser.Parse("any TestModule.Shape")!) }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);
        if (optionalClosure)
        {
            var signature = new List<ArgumentDecl>(method.CSSignature);
            signature[1] = signature[1] with { SwiftTypeSpec = Optional(closureSpec), HasDefaultArg = true };
            method = method with { CSSignature = signature };
        }
        if (withCollection)
            method = WithParameter(method, "values", ArrayOfDouble());

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.True(expected == reason, $"expected {expected?.ToString() ?? "emission"}, got {reason}: {details}");
    }

    [Fact]
    public void ValidatePropertyEmission_SettableOptionalClosureWithTupleResult_KeepsOnlyTheGetter()
    {
        // The property form: the setter builds the same direct-lane callback, and even in
        // xcframework mode the property wrapper cannot take a closure whose result has no C type, so
        // the setter is refused. The getter hands the closure back through the invoke thunk, which
        // carries the tuple result, so the property keeps it and is emitted getter-only.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new NamedTypeSpec("Swift.Int32"),
            new TupleTypeSpec(new TypeSpec[]
            {
                new NamedTypeSpec("Swift.Int32"),
                new NamedTypeSpec("Swift.Int32"),
            }));
        var property = CreateOptionalClosureProperty(closureSpec);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(
            property, new ClosureHandler(typeDatabase), typeDatabase, out _));
        Assert.True(result.ShouldEmit);
        Assert.True(MemberEmissionValidator.IsGetterOnlyClosureProperty(property, typeDatabase, out _));
    }

    [Theory]
    // The companion wrapper heap-adapts the frozen argument.
    [InlineData(true, null)]
    // The direct trampoline would receive the unmodelled frozen registers.
    [InlineData(false, SkipReason.UnsupportedClosure)]
    public void ShouldSkipMethodEmission_ClassConstructorNeedsTheCdeclAdapterForFrozenArguments(
        bool xcframework, SkipReason? expected)
    {
        // (Point) -> Void is cdecl-compatible. Only xcframework mode supplies the wrapper
        // that heap-adapts the frozen argument before it reaches the callback.
        var typeDatabase = xcframework ? CreateXCFrameworkTypeDatabase() : CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.Equal(expected, reason);
        if (expected.HasValue)
        {
            Assert.NotNull(details);
            Assert.Contains("TestModule.Point", details);
        }
    }

    [Fact]
    public void ValidatePropertyEmission_DirectModeClosureSetterWithUnmodelledArg_IsSkipped()
    {
        // Property emission validates through the pipeline and then emits its accessors directly, so
        // the gate has to be stated here or a writable `([Double], Point) -> Void` property reaches
        // the direct trampoline with the address model. Without a companion wrapper library there is
        // no @_cdecl setter to fall back on.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateClosureProperty(closureSpec, withSetter: true);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidatePropertyEmission_DirectLaneRefusesOnlyTheSetter_KeepsTheGetter()
    {
        // The property wrapper carries a bare closure SETTER only on a nongeneric class, so on a
        // struct the setter of a `(Point) -> Void` property reaches the direct trampoline, whose
        // callback lowering does not model the frozen `TestModule.Point`. The getter returns the closure through the invoke thunk on the
        // struct's @_cdecl getter wrapper, a convention the refusal does not touch, so the property
        // is emitted getter-only rather than lost.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = OnStructParent(CreateClosureProperty(closureSpec, withSetter: true));

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(ClosureEmitter.HasUnmodelledDirectLaneClosureAccessorArg(
            property, new ClosureHandler(typeDatabase), typeDatabase, out var shape));
        Assert.Contains("TestModule.Point", shape.Shape);
        Assert.True(result.ShouldEmit, $"{result.Reason}: {result.Details}");
        Assert.True(MemberEmissionValidator.IsGetterOnlyClosureProperty(property, typeDatabase, out _));
        Assert.False(MemberEmissionValidator.IsSetterOnlyClosureProperty(property, typeDatabase));
    }

    [Fact]
    public void ValidatePropertyEmission_DirectLaneRefusesTheSetterAndNoGetterIsCarried_SkipsTheProperty()
    {
        // With no wrapper library the getter has no invoke thunk either, so no accessor is left and
        // the property is skipped whole, as before.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = OnStructParent(CreateClosureProperty(closureSpec, withSetter: true));

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.False(MemberEmissionValidator.IsGetterOnlyClosureProperty(property, typeDatabase, out _));
    }

    [Fact]
    public void ValidatePropertyEmission_ClosureSetterOnNongenericClass_RoutesToThePropertyWrapper()
    {
        // In xcframework mode the property wrapper carries a bare closure setter on a nongeneric
        // class through its @_cdecl adapter whenever the closure is cdecl-compatible, so the setter
        // never reaches the direct trampoline and the property must keep binding. The two gates have
        // to agree: a skip here would drop a member the wrapper can carry.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateClosureProperty(closureSpec, withSetter: true);
        var setter = property.Accessors.OfType<SetAccessorDecl>().Single();

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);
        var wrapper = PropertyWrapperEmitter.EvaluateWrapperEligibility(
            property, new MethodEnvironment(setter.Method, typeDatabase), setter);

        Assert.True(wrapper.IsWrappable);
        Assert.True(result.ShouldEmit);
    }

    [Fact]
    public void ValidatePropertyEmission_ClosureSetterWithModelledArg_IsNotSkipped()
    {
        // The positive control: the same settable closure property with shapes whose explosion IS
        // modelled must keep binding.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), Optional(new NamedTypeSpec("Swift.String")) }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateClosureProperty(closureSpec, withSetter: true);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
    }

    [Fact]
    public void ValidatePropertyEmission_ReadOnlyClosurePropertyWithUnmodelledArg_IsNotSkipped()
    {
        // A getter hands the Swift closure BACK to C#, which invokes it through the Swift-side
        // invoke thunk — a different convention with its own argument transport. Only the setter
        // builds the reverse trampoline this schema governs, so a read-only property must not be
        // caught by the gate.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateClosureProperty(closureSpec, withSetter: false);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
    }

    [Theory]
    // The raw dispatch thunk cannot adapt the frozen argument.
    [InlineData(false, SkipReason.UnsupportedClosure)]
    // The direct trampoline can carry the array and Optional<String> registers.
    [InlineData(true, null)]
    public void ValidateSubscriptEmission_ClosureIndexNeedsADirectRegisterCarrier(
        bool modelled, SkipReason? expected)
    {
        // A closure index goes into Swift on both accessors, which import the raw dispatch thunk.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        TypeSpec second = modelled ? Optional(new NamedTypeSpec("Swift.String")) : new NamedTypeSpec("TestModule.Point");
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), second }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var subscriptDecl = CreateClosureIndexSubscript(closureSpec);

        var result = new MemberValidationPipeline(typeDatabase).ValidateSubscriptEmission(subscriptDecl, null);

        Assert.Equal(!expected.HasValue, result.ShouldEmit);
        if (expected.HasValue)
        {
            Assert.Equal(expected, result.Reason);
            Assert.Contains("TestModule.Point", result.Details);
        }
    }

    [Fact]
    public void ShouldSkipMethodEmission_DirectLaneModelledClosureArgs_IsNotSkipped()
    {
        // The positive control for the gate above: the same lane, the same constructor position,
        // and shapes whose explosion IS modelled. A gate that also rejects these would silently
        // drop members that bind correctly today.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), Optional(new NamedTypeSpec("Swift.String")) }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateClosureConstructor(closureSpec);

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out _);

        Assert.Null(reason);
    }

    [Theory]
    // The constructor wrapper takes a failable initializer on a resilient struct when it has a
    // closure, so the callback is the @_cdecl adapter's, not the direct lane's.
    [InlineData(true)]
    // The non-failable twin takes the same wrapper.
    [InlineData(false)]
    public void ShouldSkipMethodEmission_ResilientConstructorsWithACdeclClosureReachTheWrapper(bool failable)
    {
        // The closure's two-Double struct argument is a shape the direct lane cannot read, so a
        // skip here would mean the member was predicted onto that lane.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = CreateFailableResilientStructClosureConstructor(closureSpec) with { IsFailable = failable };

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out _);

        Assert.Null(reason);
    }

    [Fact]
    public void ShouldSkipMethodEmission_XCFrameworkCtorWithMetatypeSibling_IsSkipped()
    {
        // Failability is not the only wrapper refusal a closure shape cannot express. A sibling
        // parameter with no C representation — a metatype here — makes BOTH wrapper lanes decline the
        // member, and the standalone closure wrapper takes only frozen-struct initializers, so this
        // class initializer reaches the direct trampoline with its unmodelled callback argument.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = WithMetatypeParameter(CreateClosureConstructor(closureSpec));

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out var details);

        Assert.Equal(SkipReason.UnsupportedClosure, reason);
        Assert.NotNull(details);
        Assert.Contains("TestModule.Point", details!);
    }

    [Fact]
    public void ShouldSkipMethodEmission_XCFrameworkMethodWithMetatypeSibling_IsNotSkipped()
    {
        // The bound on the refusal above: an ordinary METHOD that needs a closure wrapper always gets
        // one, because the standalone closure wrapper claims it on the closure predicate alone
        // whatever the method @_cdecl wrapper made of the rest of the signature. The same metatype
        // sibling that leaves a class initializer on the direct trampoline therefore does not leave a
        // method there, and skipping it would drop a member that binds.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var method = WithMetatypeParameter(CreateClosureMethod(closureSpec));

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out _);

        Assert.Null(reason);
    }

    [Fact]
    public void ShouldSkipMethodEmission_XCFrameworkFrozenStructCtorWithMetatypeSibling_IsNotSkipped()
    {
        // The initializer-side bound. The standalone closure wrapper's constructor arm takes a
        // non-failable initializer on a frozen struct, so that one keeps its @_cdecl callback even
        // when the constructor wrapper declines the signature — only initializers OUTSIDE that arm
        // fall through to the direct trampoline.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var ctor = CreateFailableResilientStructClosureConstructor(closureSpec) with { IsFailable = false };
        var frozenParent = ((StructDecl)ctor.ParentDecl!) with { IsFrozen = true };
        var method = WithMetatypeParameter(ctor with { ParentDecl = frozenParent });

        var reason = MemberEmissionValidator.ShouldSkipMethodEmission(method, typeDatabase, out _);

        Assert.Null(reason);
    }

    [Fact]
    public void ValidatePropertyEmission_GenericStructParentClosureSetter_IsSkipped()
    {
        // The property @_cdecl wrapper defers a concrete-typed property on a generic struct that is
        // not a Collection conformer, after which the accessor falls back to the direct P/Invoke. The
        // closure shape alone therefore cannot decide the exemption: an Optional-wrapped
        // cdecl-compatible closure that IS carried on a non-generic parent is still the trampoline's
        // problem here.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = OnGenericStructParent(CreateOptionalClosureProperty(closureSpec));

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidatePropertyEmission_InheritedGenericContextClassParentClosureSetter_KeepsOnlyTheGetter()
    {
        // The generic-class exemption has a second bound: a nested class that inherits its generic
        // parameters from an enclosing generic type cannot be extended to carry the adapter, so the
        // property wrapper declines the setter even though the class arm would otherwise take it, and
        // the setter lands on the direct P/Invoke and is refused. The getter wrapper does carry such
        // a parent, so the getter stays.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = OnNestedGenericClassParent(CreateOptionalClosureProperty(closureSpec));

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
        Assert.True(MemberEmissionValidator.IsGetterOnlyClosureProperty(property, typeDatabase, out var shape));
        Assert.Contains("TestModule.Point", shape.Shape);
    }

    [Fact]
    public void ValidatePropertyEmission_GenericClassParentClosureSetter_IsNotSkipped()
    {
        // The control that keeps the generic-parent narrowing honest. The wrapper does NOT refuse
        // every generic parent: a concrete-typed instance property on a generic CLASS goes through
        // instance dispatch and is wrapped, so the same property that is refused on a generic struct
        // must keep binding here. Restating the wrapper's rule instead of consulting it is what
        // turned this into an over-skip.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = OnGenericClassParent(CreateOptionalClosureProperty(closureSpec));

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
    }

    [Fact]
    public void ValidatePropertyEmission_ModuleInternalParentClosureSetter_IsSkipped()
    {
        // A public property on a @usableFromInline internal parent slips every member-keyed guard,
        // but its @_cdecl wrapper body would have to name the internal parent from the separate
        // wrapper-compilation module, so the wrapper is refused and the accessors bind as direct
        // P/Invokes — putting the frozen struct back into a register the trampoline mis-reads.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);
        var internalParent = ((ClassDecl)property.ParentDecl!) with { IsModuleInternal = true };

        var result = new MemberValidationPipeline(typeDatabase)
            .ValidatePropertyEmission(Reparent(property, internalParent), null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidatePropertyEmission_SpiProtectedClosureSetter_IsSkipped()
    {
        // The @_spi sibling of the same rule: the wrapper module imports the binding target without
        // the @_spi group, so it cannot name the property either and the accessors fall back to the
        // direct trampoline.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);
        property.IsSpiProtected = true;

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidatePropertyEmission_CustomActorIsolatedClosureSetter_IsSkipped()
    {
        // Isolation is the fourth decl-visible wrapper refusal. A member isolated to a custom global
        // actor can only be entered through an async hop, which a synchronous @_cdecl adapter cannot
        // perform, so the wrapper declines and the accessors bind as direct P/Invokes — putting the
        // frozen struct back into a register the trampoline mis-reads.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);
        property.IsActorIsolated = true;

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidatePropertyEmission_MainActorIsolatedClosureSetter_IsNotSkipped()
    {
        // The control that keeps the isolation arm from over-skipping. @MainActor is the deliberate
        // exception in the wrapper's own isolation rule — it is exposed synchronously — so a
        // @MainActor closure setter still belongs to the wrapper lane and must keep binding.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);
        property.IsActorIsolated = true;
        property.IsMainActorIsolated = true;

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
    }

    [Fact]
    public void ValidatePropertyEmission_XCFrameworkOptionalClosureSetterWithCdeclShape_IsNotSkipped()
    {
        // The exemption's positive control for the Optional form. The property wrapper accepts an
        // Optional-wrapped closure setter whose closure is cdecl-compatible, so in xcframework mode
        // this property is the wrapper lane's concern and the frozen struct never reaches a register.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.True(result.ShouldEmit);
    }

    [Fact]
    public void ValidatePropertyEmission_DirectModeOptionalClosureSetterWithCdeclShape_IsSkipped()
    {
        // The counterpart that pins the mode conditioning on the property path: with no companion
        // wrapper library there is no lane to hand the setter to, so the same property falls back to
        // the direct trampoline and the unmodelled shape is refused.
        var typeDatabase = CreateTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var property = CreateOptionalClosureProperty(closureSpec);

        var result = new MemberValidationPipeline(typeDatabase).ValidatePropertyEmission(property, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("TestModule.Point", result.Details!);
    }

    [Fact]
    public void ValidateSubscriptEmission_ClosureElementWithUnmodelledArg_IsSkipped()
    {
        // The subscript's ELEMENT type travels into Swift on the setter, so a closure-typed element
        // builds the same reverse trampoline an index parameter does. The getter hands the same
        // closure back with no invoke thunk to call it through, which refuses the subscript first.
        var typeDatabase = CreateXCFrameworkTypeDatabase();
        var closureSpec = new ClosureTypeSpec(
            new TupleTypeSpec(new TypeSpec[] { ArrayOfDouble(), new NamedTypeSpec("TestModule.Point") }),
            TupleTypeSpec.Empty);
        closureSpec.Attributes.Add(new TypeSpecAttribute("escaping"));
        var subscriptDecl = CreateClosureElementSubscript(closureSpec);

        var result = new MemberValidationPipeline(typeDatabase).ValidateSubscriptEmission(subscriptDecl, null);

        Assert.False(result.ShouldEmit);
        Assert.Equal(SkipReason.UnsupportedClosure, result.Reason);
        Assert.Contains("subscript getter has no invoke thunk", result.Details!);
    }

    #endregion

    #region Fixtures

    private static NamedTypeSpec ArrayOfDouble() =>
        new NamedTypeSpec("Swift.Array", new NamedTypeSpec("Swift.Double"));

    private static NamedTypeSpec Optional(TypeSpec inner) =>
        new NamedTypeSpec("Swift.Optional", inner);

    /// <summary>
    /// A constructor taking one escaping closure. Constructor position is what keeps the closure on
    /// the direct trampoline in these tests: the method-closure bridge refuses initializers.
    /// </summary>
    private static MethodDecl CreateClosureConstructor(ClosureTypeSpec closureSpec)
    {
        var moduleDecl = new ModuleDecl
        {
            Name = "TestModule",
            Types = new List<TypeDecl>(),
            Protocols = new List<ProtocolDecl>(),
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Dependencies = new List<string>(),
            ParentDecl = null,
            ModuleDecl = null
        };

        var parentDecl = new ClassDecl
        {
            Name = "Host",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Host"),
            MangledName = "$s10TestModule4HostC",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Operators = new List<OperatorDecl>(),
            Types = new List<TypeDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = moduleDecl
        };

        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                Name = "_return",
                PrivateName = "_return",
                SwiftTypeSpec = new NamedTypeSpec("TestModule.Host"),
                IsGeneric = false,
                IsInOut = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            },
            new ArgumentDecl
            {
                Name = "completion",
                PrivateName = "completion",
                SwiftTypeSpec = closureSpec,
                IsGeneric = false,
                IsInOut = false,
                ParentDecl = null,
                ModuleDecl = moduleDecl
            }
        };

        return new MethodDecl
        {
            Name = "init",
            MangledName = "$s10TestModule4HostC10completionACySdGSaySdG_SSSgtcyc_tcfc",
            MethodType = MethodType.Instance,
            IsConstructor = true,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = parentDecl,
            ModuleDecl = moduleDecl
        };
    }

    /// <summary>
    /// A closure-typed property on the same host class, with or without a setter. Without a
    /// companion wrapper library its setter reaches the direct trampoline the same way a plain
    /// method's closure parameter does; in xcframework mode the property <c>@_cdecl</c> wrapper
    /// takes a cdecl-compatible setter instead.
    /// </summary>
    private static PropertyDecl CreateClosureProperty(ClosureTypeSpec closureSpec, bool withSetter)
    {
        var ctor = CreateClosureConstructor(closureSpec);

        var accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl
            {
                Method = CreateAccessorMethod(
                    ctor, "get_handler", "$s10TestModule4HostC7handlerySaySdG_AA5PointVtcvg", closureSpec)
            }
        };
        if (withSetter)
        {
            accessors.Add(new SetAccessorDecl
            {
                Method = CreateAccessorMethod(
                    ctor, "set_handler", "$s10TestModule4HostC7handlerySaySdG_AA5PointVtcvs", closureSpec)
            });
        }

        return new PropertyDecl
        {
            Name = "handler",
            SwiftTypeSpec = closureSpec,
            HasStorage = true,
            IsStatic = false,
            Accessors = accessors,
            ParentDecl = ctor.ParentDecl,
            ModuleDecl = ctor.ModuleDecl
        };
    }

    /// <summary>
    /// A plain instance method carrying the same closure parameter — the method wrapper lane's twin
    /// of <see cref="CreateClosureConstructor"/>.
    /// </summary>
    private static MethodDecl CreateClosureMethod(ClosureTypeSpec closureSpec)
    {
        var ctor = CreateClosureConstructor(closureSpec);
        var csSignature = new List<ArgumentDecl>
        {
            ctor.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("()") },
            ctor.CSSignature[1]
        };

        return ctor with
        {
            Name = "deliver",
            MangledName = "$s10TestModule4HostC7deliver10completionyySaySdG_AA5PointVtc_tF",
            IsConstructor = false,
            CSSignature = csSignature
        };
    }

    /// <summary>
    /// Appends a parameter of <paramref name="type"/> after the closure.
    /// </summary>
    private static MethodDecl WithParameter(MethodDecl method, string name, TypeSpec type)
    {
        var csSignature = new List<ArgumentDecl>(method.CSSignature)
        {
            method.CSSignature[1] with { Name = name, PrivateName = name, SwiftTypeSpec = type, HasDefaultArg = false }
        };
        return method with { CSSignature = csSignature };
    }

    /// <summary>
    /// Appends a metatype parameter — a shape neither wrapper lane can render in the C ABI, and one
    /// the closure's own type says nothing about.
    /// </summary>
    private static MethodDecl WithMetatypeParameter(MethodDecl method)
    {
        var csSignature = new List<ArgumentDecl>(method.CSSignature)
        {
            method.CSSignature[1] with
            {
                Name = "kind",
                PrivateName = "kind",
                SwiftTypeSpec = new NamedTypeSpec("TestModule.Point.Type")
            }
        };

        return method with { CSSignature = csSignature };
    }

    /// <summary>
    /// The same constructor re-parented onto a resilient struct and made failable — the one shape the
    /// constructor <c>@_cdecl</c> wrapper refuses outright.
    /// </summary>
    private static MethodDecl CreateFailableResilientStructClosureConstructor(ClosureTypeSpec closureSpec)
    {
        var ctor = CreateClosureConstructor(closureSpec);
        var structParent = new StructDecl
        {
            Name = "Box",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Box"),
            MangledName = "$s10TestModule3BoxV",
            IsFrozen = false,
            MetadataAccessor = "$s10TestModule3BoxVMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Operators = new List<OperatorDecl>(),
            Types = new List<TypeDecl>(),
            GenericParameters = new List<GenericArgumentDecl>(),
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = ctor.ModuleDecl
        };

        var csSignature = new List<ArgumentDecl>
        {
            ctor.CSSignature[0] with { SwiftTypeSpec = new NamedTypeSpec("TestModule.Box") },
            ctor.CSSignature[1]
        };

        return ctor with { IsFailable = true, CSSignature = csSignature, ParentDecl = structParent };
    }

    /// <summary>
    /// A settable property whose declared type is <c>Optional&lt;closure&gt;</c> — the one closure
    /// property shape the property <c>@_cdecl</c> wrapper is willing to carry.
    /// </summary>
    private static PropertyDecl CreateOptionalClosureProperty(ClosureTypeSpec closureSpec)
    {
        var property = CreateClosureProperty(closureSpec, withSetter: true);
        return property with { SwiftTypeSpec = new NamedTypeSpec("Swift.Optional", closureSpec) };
    }

    /// <summary>
    /// Re-parents a property onto a generic version of the same host CLASS — the generic parent the
    /// property <c>@_cdecl</c> wrapper still carries, because a concrete-typed instance property
    /// reaches its storage through ordinary instance dispatch.
    /// </summary>
    private static PropertyDecl OnGenericClassParent(PropertyDecl property)
    {
        var genericParent = ((ClassDecl)property.ParentDecl!) with
        {
            GenericParameters = new List<GenericArgumentDecl> { OneTypeParameter() }
        };

        return Reparent(property, genericParent);
    }

    /// <summary>
    /// Re-parents a property onto a generic class NESTED in a generic class that declares the same
    /// type parameter — the inherited-generic-context shape the property wrapper declines because the
    /// conformance extension it would need cannot name the outer type's unresolved parameter.
    /// </summary>
    private static PropertyDecl OnNestedGenericClassParent(PropertyDecl property)
    {
        var inner = (ClassDecl)OnGenericClassParent(property).ParentDecl!;
        var outer = inner with
        {
            Name = "Outer",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Outer"),
            MangledName = "$s10TestModule5OuterC"
        };

        return Reparent(property, inner with { ParentDecl = outer });
    }

    /// <summary>
    /// Re-parents a property onto a generic STRUCT that conforms to nothing — the generic parent the
    /// property <c>@_cdecl</c> wrapper defers, leaving the accessor on the direct P/Invoke.
    /// </summary>
    private static PropertyDecl OnGenericStructParent(PropertyDecl property)
    {
        var structParent = new StructDecl
        {
            Name = "Box",
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("TestModule.Box"),
            MangledName = "$s10TestModule3BoxV",
            IsFrozen = false,
            MetadataAccessor = "$s10TestModule3BoxVMa",
            Properties = new List<PropertyDecl>(),
            Methods = new List<MethodDecl>(),
            Subscripts = new List<SubscriptDecl>(),
            Operators = new List<OperatorDecl>(),
            Types = new List<TypeDecl>(),
            GenericParameters = new List<GenericArgumentDecl> { OneTypeParameter() },
            Conformances = new List<TypeConformance>(),
            ParentDecl = null,
            ModuleDecl = property.ModuleDecl
        };

        return Reparent(property, structParent);
    }

    /// <summary>Re-parents a property onto a nongeneric STRUCT.</summary>
    private static PropertyDecl OnStructParent(PropertyDecl property)
    {
        var structParent = (StructDecl)OnGenericStructParent(property).ParentDecl!;
        return Reparent(property, structParent with { GenericParameters = new List<GenericArgumentDecl>() });
    }

    /// <summary>
    /// Moves a property onto <paramref name="parent"/>, its accessors with it: each accessor's wrapper
    /// is judged against the accessor's own parent, so a property moved alone would be judged on two.
    /// </summary>
    private static PropertyDecl Reparent(PropertyDecl property, TypeDecl parent)
        => property with
        {
            ParentDecl = parent,
            Accessors = property.Accessors
                .Select(a => a with { Method = a.Method with { ParentDecl = parent } })
                .ToList(),
        };

    private static GenericArgumentDecl OneTypeParameter() =>
        new GenericArgumentDecl("τ_0_0", "T", new List<GenericParameterConformance>(),
            new List<GenericParameterConformance>());

    /// <summary>
    /// A read-write subscript whose ELEMENT type is the closure under test — the setter hands it to
    /// Swift exactly as an index parameter would.
    /// </summary>
    private static SubscriptDecl CreateClosureElementSubscript(ClosureTypeSpec closureSpec)
    {
        var subscriptDecl = CreateClosureIndexSubscript(closureSpec);
        var indexParam = subscriptDecl.IndexParameters[0] with
        {
            Name = "index",
            PrivateName = "index",
            SwiftTypeSpec = new NamedTypeSpec("Swift.Int")
        };

        return subscriptDecl with
        {
            ReturnTypeSpec = closureSpec,
            IndexParameters = new List<ArgumentDecl> { indexParam }
        };
    }

    /// <summary>
    /// A read-write subscript whose single index parameter is the closure under test.
    /// </summary>
    private static SubscriptDecl CreateClosureIndexSubscript(ClosureTypeSpec closureSpec)
    {
        var ctor = CreateClosureConstructor(closureSpec);
        var elementSpec = new NamedTypeSpec("Swift.Int");

        var accessors = new List<AccessorDecl>
        {
            new GetAccessorDecl
            {
                Method = CreateAccessorMethod(
                    ctor, "get_subscript", "$s10TestModule4HostCySiySaySdG_AA5PointVtccig", closureSpec)
            },
            new SetAccessorDecl
            {
                Method = CreateAccessorMethod(
                    ctor, "set_subscript", "$s10TestModule4HostCySiySaySdG_AA5PointVtccis", closureSpec)
            }
        };

        return new SubscriptDecl
        {
            Name = "subscript",
            ReturnTypeSpec = elementSpec,
            IndexParameters = new List<ArgumentDecl> { ctor.CSSignature[1] },
            IsStatic = false,
            Accessors = accessors,
            MangledName = "$s10TestModule4HostCySiySaySdG_AA5PointVtcci",
            ParentDecl = ctor.ParentDecl,
            ModuleDecl = ctor.ModuleDecl
        };
    }

    private static MethodDecl CreateAccessorMethod(
        MethodDecl ctor, string name, string mangledName, ClosureTypeSpec closureSpec)
    {
        var csSignature = new List<ArgumentDecl>
        {
            new ArgumentDecl
            {
                Name = "_return",
                PrivateName = "_return",
                SwiftTypeSpec = new NamedTypeSpec("Swift.Void"),
                IsGeneric = false,
                IsInOut = false,
                ParentDecl = null,
                ModuleDecl = ctor.ModuleDecl
            },
            ctor.CSSignature[1]
        };

        return new MethodDecl
        {
            Name = name,
            MangledName = mangledName,
            MethodType = MethodType.Instance,
            IsConstructor = false,
            IsAccessor = true,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
            CSSignature = csSignature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = ctor.ParentDecl,
            ModuleDecl = ctor.ModuleDecl
        };
    }

    /// <summary>
    /// The same registry configured for xcframework mode, where a companion wrapper library exists
    /// and the <c>@_cdecl</c> / bridge lanes can actually claim a member.
    /// </summary>
    private static TypeDatabase CreateXCFrameworkTypeDatabase()
    {
        var typeDatabase = CreateTypeDatabase();
        typeDatabase.AsyncLibraryName = "TestBindings";
        return typeDatabase;
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();

        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        Register(swiftModule, "Swift.Int", CSharpTypeName.NIntType,
            "$sSiMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Double", CSharpTypeName.FromNamespaceAndName("System", "Double"),
            "$sSdMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Int32", CSharpTypeName.FromNamespaceAndName("System", "Int32"),
            "$ss5Int32VMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Bool", CSharpTypeName.FromNamespaceAndName("System", "Boolean"),
            "$sSbMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.String", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftString"),
            "$sSSMa", TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Optional", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftOptional"),
            "$sSqMa", TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Array", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArray"),
            "$sSaMa", TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.ArraySlice", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftArraySlice"),
            "$ss10ArraySliceVMa", TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct);
        Register(swiftModule, "Swift.Result", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftResult"),
            "$ss6ResultOMa", TypeRecordFlags.Frozen | TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Enum);
        Register(swiftModule, "Swift.Error", CSharpTypeName.FromNamespaceAndName("Swift", "SwiftError"),
            "$ss5ErrorPMa", TypeRecordFlags.None, TypeRecordKind.Protocol);
        typeDatabase.AddModuleDatabase(swiftModule);

        var testModule = new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib");
        Register(testModule, "TestModule.Loader", CSharpTypeName.FromNamespaceAndName("TestModule", "Loader"),
            "$s10TestModule6LoaderCMa", TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Class);
        // Frozen struct of two Doubles — the field-wise/FPR explosion the model refuses.
        Register(testModule, "TestModule.Point", CSharpTypeName.FromNamespaceAndName("TestModule", "Point"),
            "$s10TestModule5PointVMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        // Resilient struct — no visible layout, so Swift passes it indirectly.
        Register(testModule, "TestModule.Settings", CSharpTypeName.FromNamespaceAndName("TestModule", "Settings"),
            "$s10TestModule8SettingsVMa", TypeRecordFlags.RequiresMemoryManagement, TypeRecordKind.Struct);
        // @frozen enum carrying payloads — loadable, so Swift explodes it into registers.
        Register(testModule, "TestModule.Outcome", CSharpTypeName.FromNamespaceAndName("TestModule", "Outcome"),
            "$s10TestModule7OutcomeOMa", TypeRecordFlags.Frozen, TypeRecordKind.Enum);
        // Resilient payload enum — address-only, so the indirect model is the correct one.
        Register(testModule, "TestModule.Phase", CSharpTypeName.FromNamespaceAndName("TestModule", "Phase"),
            "$s10TestModule5PhaseOMa", TypeRecordFlags.None, TypeRecordKind.Enum);
        // @frozen no-payload enum — fixed layout, so Swift passes it in a register, but what it puts
        // there is the declaration-order tag sized to the case count, not the raw value the P/Invoke
        // translation declares.
        Register(testModule, "TestModule.Mode", CSharpTypeName.FromNamespaceAndName("TestModule", "Mode"),
            "$s10TestModule4ModeOMa", TypeRecordFlags.Frozen | TypeRecordFlags.SimpleEnum, TypeRecordKind.Enum);
        // Resilient no-payload enum — the case count can grow, so Swift passes its address while the
        // P/Invoke translation still declares an integer.
        Register(testModule, "TestModule.Stage", CSharpTypeName.FromNamespaceAndName("TestModule", "Stage"),
            "$s10TestModule5StageOMa", TypeRecordFlags.SimpleEnum, TypeRecordKind.Enum);
        // A class-bound protocol: its existential is the two-word [instance][witness table] pair.
        Register(testModule, "TestModule.Shape", CSharpTypeName.FromNamespaceAndName("TestModule", "IShape"),
            "$s10TestModule5ShapeMp", TypeRecordFlags.ClassBound, TypeRecordKind.Protocol);
        // A custom frozen struct nested in another type: the constructor wrapper takes it by address.
        Register(testModule, "TestModule.Frame.Origin", CSharpTypeName.FromNamespaceAndName("TestModule", "Origin"),
            "$s10TestModule5FrameV6OriginVMa", TypeRecordFlags.Frozen, TypeRecordKind.Struct);
        // A non-copyable struct: the constructor wrapper borrows or consumes it through a pointer.
        Register(testModule, "TestModule.Token", CSharpTypeName.FromNamespaceAndName("TestModule", "Token"),
            "$s10TestModule5TokenVMa", TypeRecordFlags.Frozen | TypeRecordFlags.NonCopyable, TypeRecordKind.Struct);
        // An unconstrained protocol: its existential is the five-word opaque container.
        Register(testModule, "TestModule.Encoding", CSharpTypeName.FromNamespaceAndName("TestModule", "IEncoding"),
            "$s10TestModule8EncodingMp", TypeRecordFlags.None, TypeRecordKind.Protocol);
        typeDatabase.AddModuleDatabase(testModule);

        return typeDatabase;
    }

    private static void Register(ModuleTypeDatabase module, string swiftName, CSharpTypeName csharpName,
        string metadata, TypeRecordFlags flags, TypeRecordKind kind)
    {
        var name = SwiftTypeName.FromModuleQualifiedName(swiftName);
        module.RegisterType(name, new TypeRecord
        {
            SwiftTypeName = name,
            CSharpTypeName = csharpName,
            MetadataAccessor = metadata,
            Flags = flags,
            Kind = kind
        });
    }

    #endregion
}
