// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using BindingsGeneration.Demangling;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// The ABI parser's reading of Swift's <c>open</c>/<c>public</c> split and of initializer kinds, and
/// the <see cref="SwiftOverridability"/> predicate over it. The node shapes mirror what the ABI
/// descriptor records: <c>isOpen</c> sits on each declaration and accessor exactly where an outside
/// override is allowed (an <c>open</c> member of a <c>public</c> class reads false, an
/// <c>open private(set)</c> property lists only its getter), and <c>init_kind</c> names designated and
/// convenience initializers. A Swift declaration is open only where the interface's <c>open</c>
/// modifier (<see cref="SwiftInterfaceFacts.OpenDeclarations"/>) agrees: a descriptor from some builds
/// marks plain <c>public</c> members <c>isOpen</c> too. Unless a test says otherwise, the interface
/// declares <c>open</c> every declaration the tests name (<see cref="InterfaceOpen"/>), so the
/// descriptor's key decides.
/// </summary>
public class OverridabilityParserTests
{
    [Fact]
    public void OpenClass_OpenMember_IsSwiftOverridable()
    {
        var cls = ParseClass(isOpenClass: true, Method("speak", isOpen: true));
        Assert.True(cls.IsOpen);
        var method = cls.Methods.Single();
        Assert.True(method.IsOpen);
        Assert.True(method.IsSwiftOverridable);
    }

    [Fact]
    public void OpenClass_PublicMember_IsNotSwiftOverridable()
    {
        var cls = ParseClass(isOpenClass: true, Method("speak", isOpen: false));
        var method = cls.Methods.Single();
        Assert.False(method.IsOpen);
        Assert.False(method.IsSwiftOverridable);
    }

    [Fact]
    public void PublicClass_IsNotOpen_AndNoMemberIsOverridable()
    {
        // The descriptor never marks a member of a public class open, but the predicate does not lean
        // on that: a member flagged open in a non-open class still reads non-overridable.
        var cls = ParseClass(isOpenClass: false, Method("speak", isOpen: true));
        Assert.False(cls.IsOpen);
        Assert.False(cls.Methods.Single().IsSwiftOverridable);
    }

    [Fact]
    public void OpenClass_FinalMember_IsNotSwiftOverridable()
    {
        var method = Method("speak", isOpen: false);
        method.DeclAttributes = new[] { "Final", "AccessControl" };
        var parsed = ParseClass(isOpenClass: true, method).Methods.Single();
        Assert.True(parsed.IsFinal);
        Assert.False(parsed.IsSwiftOverridable);
    }

    [Fact]
    public void OpenClass_ExtensionMember_IsNotSwiftOverridable()
    {
        // `@objc open` is the one spelling an extension member may carry; its isOpen still reads true,
        // and the predicate refuses it because an extension member has no vtable slot.
        var method = Method("speak", isOpen: true);
        method.isFromExtension = true;
        var parsed = ParseClass(isOpenClass: true, method).Methods.Single();
        Assert.True(parsed.IsOpen);
        Assert.True(parsed.IsExtensionMethod);
        Assert.False(parsed.IsSwiftOverridable);
    }

    [Fact]
    public void FinalOpenClass_NoMemberIsOverridable()
    {
        var parsed = ParseClass(isOpenClass: true, Method("speak", isOpen: true), classAttributes: new[] { "Final" });
        Assert.False(parsed.Methods.Single().IsSwiftOverridable);
    }

    [Fact]
    public void OpenProperty_OpenAndOverridable()
    {
        var property = Property("name", isOpen: true, getterOpen: true, setterOpen: true);
        var cls = ParseClass(isOpenClass: true, property);
        var parsed = cls.Properties.Single();
        Assert.True(parsed.IsOpen);
        Assert.True(parsed.IsSwiftOverridable);
    }

    [Fact]
    public void PublicProperty_InOpenClass_IsNotOverridable()
    {
        var cls = ParseClass(isOpenClass: true, Property("name", isOpen: false, getterOpen: false, setterOpen: false));
        var parsed = cls.Properties.Single();
        Assert.False(parsed.IsOpen);
        Assert.False(parsed.IsSwiftOverridable);
    }

    [Fact]
    public void OpenPrivateSetProperty_ReadsOpenGetterOnly()
    {
        // `open private(set) var`: the descriptor lists only the getter, open; the private setter is
        // not ABI-public at all.
        var cls = ParseClass(isOpenClass: true, Property("name", isOpen: true, getterOpen: true, setterOpen: null));
        var parsed = cls.Properties.Single();
        Assert.True(parsed.IsSwiftOverridable);
        Assert.True(Getter(parsed).IsOpen);
        Assert.Null(Setter(parsed));
    }

    [Fact]
    public void OpenPropertyWithPublicSetter_ReadsEachAccessorApart()
    {
        // An accessor answers for itself, so an accessor narrower than its property (a descriptor
        // that records the setter without isOpen) reads apart from the getter.
        var cls = ParseClass(isOpenClass: true, Property("name", isOpen: true, getterOpen: true, setterOpen: false));
        var parsed = cls.Properties.Single();
        Assert.True(Getter(parsed).IsOpen);
        Assert.False(Setter(parsed).IsOpen);
    }

    [Fact]
    public void OpenSubscript_ReadsOpenAndFinal()
    {
        var open = ParseClass(isOpenClass: true, Subscript(isOpen: true, final: false)).Subscripts.Single();
        Assert.True(open.IsOpen);
        Assert.True(open.IsSwiftOverridable);

        var final = ParseClass(isOpenClass: true, Subscript(isOpen: false, final: true)).Subscripts.Single();
        Assert.True(final.IsFinal);
        Assert.False(final.IsSwiftOverridable);
    }

    [Fact]
    public void PublicMember_UnderALyingIsOpen_IsNotOpen()
    {
        // The descriptor marks a plain `public` member of an open class `isOpen`; the interface
        // declares only the class `open`. Overriding the member outside the module is a swiftc error.
        var facts = Open("Base");
        var cls = ParseClass(isOpenClass: true, facts,
            Method("speak", isOpen: true),
            Property("name", isOpen: true, getterOpen: true, setterOpen: true),
            Subscript(isOpen: true, final: false));
        Assert.True(cls.IsOpen);
        var method = cls.Methods.Single();
        Assert.False(method.IsOpen);
        Assert.False(method.IsSwiftOverridable);
        var property = cls.Properties.Single();
        Assert.False(property.IsOpen);
        Assert.False(property.IsSwiftOverridable);
        Assert.False(Getter(property).IsOpen);
        Assert.False(Setter(property).IsOpen);
        var subscript = cls.Subscripts.Single();
        Assert.False(subscript.IsOpen);
        Assert.All(subscript.Accessors, a => Assert.False(a.Method.IsOpen));
    }

    [Fact]
    public void OpenMember_TheInterfaceDeclaresOpen_IsOpen()
    {
        var cls = ParseClass(isOpenClass: true, Open("Base", "Base.speak()", "Base.name", "Base.subscript(_:)"),
            Method("speak", isOpen: true),
            Property("name", isOpen: true, getterOpen: true, setterOpen: true),
            Subscript(isOpen: true, final: false));
        Assert.True(cls.Methods.Single().IsSwiftOverridable);
        Assert.True(cls.Properties.Single().IsSwiftOverridable);
        Assert.True(Setter(cls.Properties.Single()).IsOpen);
        Assert.True(cls.Subscripts.Single().IsSwiftOverridable);
    }

    [Fact]
    public void Class_UnderALyingIsOpen_IsNotOpen()
    {
        var cls = ParseClass(isOpenClass: true, Open("Base.speak()"), Method("speak", isOpen: true));
        Assert.False(cls.IsOpen);
        Assert.False(cls.Methods.Single().IsSwiftOverridable);
    }

    [Fact]
    public void NoInterface_NothingIsOpen()
    {
        // With no interface read there is no record of `open`, and the descriptor's key alone is not
        // trusted: the class binds with no overridable slot.
        var cls = ParseClass(isOpenClass: true, SwiftInterfaceFacts.Empty, Method("speak", isOpen: true));
        Assert.False(cls.IsOpen);
        Assert.False(cls.Methods.Single().IsOpen);
    }

    [Fact]
    public void InterfaceOpen_WithoutTheDescriptorsKey_IsNotOpen()
    {
        // Both have to agree: an `open` member of a `public` class reads isOpen false, and the
        // interface still spells it `open`.
        var cls = ParseClass(isOpenClass: true, Method("speak", isOpen: false));
        Assert.False(cls.Methods.Single().IsOpen);
    }

    [Theory]
    [InlineData("static Base.speak()", true)]
    [InlineData("Base.speak()", false)]
    public void TypeMember_IsKeyedStatic(string key, bool open)
    {
        var method = Method("speak", isOpen: true);
        method.@static = true;
        var parsed = ParseClass(isOpenClass: true, Open("Base", key), method).Methods.Single();
        Assert.Equal(open, parsed.IsOpen);
    }

    [Fact]
    public void OverloadedMember_IsKeyedBySignature()
    {
        // Overloads of one printed name that disagree are recorded under their parameter signature.
        var open = MethodWithIntParameter("take", isOpen: true);
        var parsed = ParseClass(isOpenClass: true, Open("Base", "Base.take(_:)|Int"), open).Methods.Single();
        Assert.True(parsed.IsOpen);

        var other = ParseClass(isOpenClass: true, Open("Base", "Base.take(_:)|String"), MethodWithIntParameter("take", isOpen: true)).Methods.Single();
        Assert.False(other.IsOpen);
    }

    [Fact]
    public void OverloadWithoutParameters_IsKeyedByItsEmptySignature()
    {
        // `open func speak()` beside a `public func speak() async`: the sync overload's key carries an
        // empty signature, and that alone marks it open.
        var parsed = ParseClass(isOpenClass: true, Open("Base", "Base.speak()|"), Method("speak", isOpen: true)).Methods.Single();
        Assert.True(parsed.IsOpen);
    }

    [Fact]
    public void ObjectiveCDeclaredMember_KeepsTheDescriptorsReading()
    {
        // A declaration Clang imports has no interface entry; its descriptor key stands.
        var method = Method("speak", isOpen: true);
        method.usr = "c:objc(cs)Base(im)speak";
        var parsed = ParseClass(isOpenClass: true, Open("Base"), method).Methods.Single();
        Assert.True(parsed.IsOpen);

        var swiftObjC = Method("speak", isOpen: true);
        swiftObjC.usr = "c:@M@TestModule@objc(cs)Base(im)speak";
        Assert.False(ParseClass(isOpenClass: true, Open("Base"), swiftObjC).Methods.Single().IsOpen);
    }

    [Fact]
    public void DesignatedInitializer_ReadsDesignated()
    {
        var init = ParseClass(isOpenClass: true, Initializer("init(g:)", initKind: "Designated")).Methods.Single();
        Assert.Equal(SwiftInitializerKind.Designated, init.InitializerKind);
        Assert.False(init.IsRequiredInitializer);
        Assert.Equal(SwiftInitializerFailability.NonFailable, init.InitializerFailability);
        Assert.False(init.IsSwiftOverridable);
    }

    [Fact]
    public void ConvenienceInitializer_ReadsConvenience()
    {
        var node = Initializer("init(g:)", initKind: "Convenience");
        node.DeclAttributes = new[] { "Convenience", "AccessControl" };
        var init = ParseClass(isOpenClass: true, node).Methods.Single();
        Assert.Equal(SwiftInitializerKind.Convenience, init.InitializerKind);
    }

    [Fact]
    public void RequiredInitializer_ReadsRequiredDesignated()
    {
        var node = Initializer("init(g:)", initKind: "Designated");
        node.DeclAttributes = new[] { "Required", "AccessControl" };
        var init = ParseClass(isOpenClass: true, node).Methods.Single();
        Assert.Equal(SwiftInitializerKind.Designated, init.InitializerKind);
        Assert.True(init.IsRequiredInitializer);
    }

    [Fact]
    public void FailableInitializer_ReadsFailable_WithoutAnInterfaceFact()
    {
        var init = ParseClass(isOpenClass: true, Initializer("init(g:)", initKind: "Designated", failable: true)).Methods.Single();
        Assert.True(init.IsFailable);
        Assert.Equal(SwiftInitializerFailability.Failable, init.InitializerFailability);
    }

    [Theory]
    [InlineData("Base.init(g:)")]
    [InlineData("Base.init(g:)|Int")]
    public void ImplicitlyUnwrappedInitializer_ReadsFromTheInterfaceFact(string factKey)
    {
        // `init!` and `init?` print the same Optional return in the descriptor; only the interface
        // text separates them.
        var facts = SwiftInterfaceFacts.Empty with { ImplicitlyUnwrappedInitializers = new HashSet<string> { factKey } };
        var init = ParseClass(isOpenClass: true, facts, Initializer("init(g:)", initKind: "Designated", failable: true)).Methods.Single();
        Assert.Equal(SwiftInitializerFailability.ImplicitlyUnwrapped, init.InitializerFailability);
    }

    [Fact]
    public void ImplicitlyUnwrappedFact_ForAnotherOverload_LeavesInitFailable()
    {
        var facts = SwiftInterfaceFacts.Empty with { ImplicitlyUnwrappedInitializers = new HashSet<string> { "Base.init(g:)|String" } };
        var init = ParseClass(isOpenClass: true, facts, Initializer("init(g:)", initKind: "Designated", failable: true)).Methods.Single();
        Assert.Equal(SwiftInitializerFailability.Failable, init.InitializerFailability);
    }

    [Fact]
    public void NonInitializer_ReadsNotAnInitializer()
    {
        var method = ParseClass(isOpenClass: true, Method("speak", isOpen: true)).Methods.Single();
        Assert.Equal(SwiftInitializerKind.NotAnInitializer, method.InitializerKind);
    }

    [Fact]
    public void NestedOpenClass_ReadsItsOwnAccess()
    {
        var outer = Node("TypeDecl", "Outer", "$s10TestModule5OuterCN", "Class");
        outer.isOpen = false;
        var inner = Node("TypeDecl", "Inner", "$s10TestModule5OuterC5InnerCN", "Class");
        inner.isOpen = true;
        var method = Method("speak", isOpen: true, owner: "$s10TestModule5OuterC5InnerC");
        inner.Children = new[] { method };
        outer.Children = new[] { inner };

        var result = ParseRoot(InterfaceOpen, outer);
        var outerDecl = (ClassDecl)result.ModuleDecl.Types.Single();
        var innerDecl = (ClassDecl)outerDecl.Types.Single();
        Assert.False(outerDecl.IsOpen);
        Assert.True(innerDecl.IsOpen);
        Assert.True(innerDecl.Methods.Single().IsSwiftOverridable);
    }

    // ---- helpers ----

    private static MethodDecl Getter(PropertyDecl property) =>
        property.Accessors.OfType<GetAccessorDecl>().Single().Method;

    private static MethodDecl Setter(PropertyDecl property) =>
        property.Accessors.OfType<SetAccessorDecl>().SingleOrDefault()?.Method;

    /// <summary>An interface that declares <c>open</c> every class and member these tests name.</summary>
    private static SwiftInterfaceFacts InterfaceOpen => Open(
        "Base", "Base.speak()", "Base.name", "Base.subscript(_:)", "Outer", "Outer.Inner", "Outer.Inner.speak()");

    private static SwiftInterfaceFacts Open(params string[] keys) =>
        SwiftInterfaceFacts.Empty with { OpenDeclarations = new HashSet<string>(keys, StringComparer.Ordinal) };

    private static ClassDecl ParseClass(bool isOpenClass, params Node[] members) =>
        ParseClass(isOpenClass, InterfaceOpen, members);

    private static ClassDecl ParseClass(bool isOpenClass, SwiftInterfaceFacts facts, params Node[] members) =>
        ParseClass(isOpenClass, facts, members, classAttributes: null);

    private static ClassDecl ParseClass(bool isOpenClass, Node member, string[] classAttributes) =>
        ParseClass(isOpenClass, InterfaceOpen, new[] { member }, classAttributes);

    private static ClassDecl ParseClass(bool isOpenClass, SwiftInterfaceFacts facts, Node[] members, string[] classAttributes)
    {
        var cls = Node("TypeDecl", "Base", "$s10TestModule4BaseCN", "Class");
        cls.isOpen = isOpenClass;
        if (classAttributes != null)
            cls.DeclAttributes = classAttributes.Append("AccessControl").ToArray();
        cls.Children = members;
        return (ClassDecl)ParseRoot(facts, cls).ModuleDecl.Types.Single();
    }

    private static ModuleParsingResult ParseRoot(SwiftInterfaceFacts facts, params Node[] nodes)
    {
        var root = new ABIRootNode
        {
            ABIRoot = new RootNode
            {
                Kind = "Root", Name = "Root", PrintedName = "Root",
                Children = new[] { Node("Import", "TestModule", "$s") }.Concat(nodes).ToArray()
            }
        };
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, JsonConvert.SerializeObject(root));
            var constructor = typeof(DemanglingResults).GetConstructor(BindingFlags.NonPublic | BindingFlags.Instance,
                binder: null, new[] { typeof(IReduction[]), typeof(HashSet<string>) }, modifiers: null);
            var demangling = (DemanglingResults)constructor!.Invoke(new object[] { Array.Empty<IReduction>(), new HashSet<string>() });
            return new SwiftABIParser(path, new TypeDatabase(), demangling, NullLogger<SwiftABIParser>.Instance, facts).ParseModule();
        }
        finally { File.Delete(path); }
    }

    private static Node Method(string name, bool isOpen, string owner = "$s10TestModule4BaseC")
    {
        var method = Node("Function", name, $"{owner}{name.Length}{name}yyF", "Func");
        method.PrintedName = $"{name}()";
        method.isOpen = isOpen;
        method.Children = new[] { Nominal("Void") };
        return method;
    }

    private static Node MethodWithIntParameter(string name, bool isOpen)
    {
        var method = Node("Function", name, $"$s10TestModule4BaseC{name.Length}{name}yySiF", "Func");
        method.PrintedName = $"{name}(_:)";
        method.isOpen = isOpen;
        method.Children = new[] { Nominal("Void"), Nominal("Int") };
        return method;
    }

    private static Node Property(string name, bool isOpen, bool getterOpen, bool? setterOpen)
    {
        var mangledBase = $"$s10TestModule4BaseC{name.Length}{name}SS";
        var property = Node("Var", name, mangledBase + "vp", "Var");
        property.isOpen = isOpen;
        property.Children = new[] { Nominal("String") };
        var getter = Node("Accessor", $"{name}_Get", mangledBase + "vg", "Accessor");
        getter.AccessorKind = "get";
        getter.isOpen = getterOpen;
        getter.Children = new[] { Nominal("String") };
        var accessors = new List<Node> { getter };
        if (setterOpen is bool setterIsOpen)
        {
            var setter = Node("Accessor", $"{name}_Set", mangledBase + "vs", "Accessor");
            setter.AccessorKind = "set";
            setter.isOpen = setterIsOpen;
            setter.Children = new[] { Nominal("Void"), Nominal("String") };
            accessors.Add(setter);
        }
        property.Accessors = accessors.ToArray();
        return property;
    }

    private static Node Subscript(bool isOpen, bool final)
    {
        var subscript = Node("Subscript", "subscript", "$s10TestModule4BaseCyS2icip", "Subscript");
        subscript.PrintedName = "subscript(_:)";
        subscript.isOpen = isOpen;
        if (final)
            subscript.DeclAttributes = new[] { "Final", "AccessControl" };
        subscript.Children = new[] { Nominal("Int"), Nominal("Int") };
        var getter = Node("Accessor", "_Get", "$s10TestModule4BaseCyS2icig", "Accessor");
        getter.AccessorKind = "get";
        getter.isOpen = isOpen;
        getter.Children = new[] { Nominal("Int"), Nominal("Int") };
        subscript.Accessors = new[] { getter };
        return subscript;
    }

    private static Node Initializer(string printedName, string initKind, bool failable = false)
    {
        var init = Node("Constructor", "init", "$s10TestModule4BaseC1gACSi_tcfc", "Constructor");
        init.PrintedName = printedName;
        init.init_kind = initKind;
        var selfType = Node("TypeNominal", "Base", "$s");
        selfType.PrintedName = "TestModule.Base";
        Node returnType = selfType;
        if (failable)
        {
            returnType = Node("TypeNominal", "Optional", "$s", module: "Swift");
            returnType.PrintedName = "TestModule.Base?";
            returnType.Children = new[] { selfType };
        }
        init.Children = new[] { returnType, Nominal("Int") };
        return init;
    }

    private static Node Nominal(string name)
    {
        var node = Node("TypeNominal", name, "$s", module: "Swift");
        node.PrintedName = "Swift." + name;
        return node;
    }

    private static Node Node(string kind, string name, string mangled, string declKind = "", string module = "TestModule") => new()
    {
        Kind = kind, DeclKind = declKind, Name = name, PrintedName = name, MangledName = mangled,
        ModuleName = module, DeclAttributes = new[] { "AccessControl" }, @static = false,
        IsInternal = false, GenericSig = null, sugared_genericSig = null, throwing = false,
        AccessorKind = null, EnumRawTypeName = null, paramValueOwnership = null, hasDefaultArg = null,
        Children = Array.Empty<Node>(), Conformances = Array.Empty<Node>(), Accessors = Array.Empty<Node>()
    };
}
