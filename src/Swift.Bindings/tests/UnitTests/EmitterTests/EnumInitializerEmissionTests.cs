// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An enum's own initializers and its cases' associated-value defaults. An enum bound as a C# enum
/// binds its initializers as static factories on its extension class, each calling a <c>@_cdecl</c>
/// wrapper that runs the initializer and hands back the case. A case factory takes a default C# can
/// spell as an optional parameter and gets a shorter overload, whose wrapper leaves the value to
/// Swift, for a default it cannot.
/// </summary>
[Collection("ReportCollector")]
public class EnumInitializerEmissionTests
{
    [Fact]
    public void SimpleEnum_InitializersBecomeExtensionClassFactories_NamedApartByLabels()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var level = CreateEnum("Level", module);
        level.RawValueTypeName = "Int";
        level.Cases.Add(CreateCase("low"));
        level.Cases.Add(CreateCase("high"));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO8rawValueACSgSi_tcfC", failable: true, ("rawValue", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelOACycfC"));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO5indexACSi_tcfC", failable: false, ("index", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO5scoreACSi_tcfC", failable: false, ("score", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO4codeACSgSi_tcfC", failable: true, ("code", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO7parsingACSi_tKcfC", failable: false, ("parsing", "Swift.Int")) with { Throws = true });

        var (cs, swift, report) = Emit(level, module);

        Assert.Contains("public enum Level", cs);
        Assert.Matches(@"public static Level Create\(\)", cs);
        Assert.Matches(@"public static Level CreateWithIndex\(nint index\)", cs);
        Assert.Matches(@"public static Level CreateWithScore\(nint score\)", cs);
        Assert.Matches(@"public static unsafe bool TryCreate\(nint code, out Level result\)", cs);
        // Every factory's entry point is a wrapper this run wrote.
        foreach (Match m in Regex.Matches(cs, "EntryPoint = \"(SBW_TestModule_Level_init_[0-9A-F]+)\""))
            Assert.Contains($"@_cdecl(\"{m.Groups[1].Value}\")", swift);
        Assert.Equal(4, Regex.Matches(cs, "EntryPoint = \"SBW_TestModule_Level_init_").Count);
        Assert.Contains("TestModule.Level(index: index)", swift);
        Assert.Contains("guard let result = TestModule.Level(code: code) else", swift);

        // The throwing initializer has no error route on the extension class and stays reported.
        var skipped = Assert.Single(report.SkippedItems, s => s.ContainingType == "TestModule.Level" && s.Name == "init");
        Assert.Contains("no route for a Swift error", skipped.Details);
    }

    [Fact]
    public void SimpleEnum_InitializersWhoseParameterListsCannotBeToldApart_AreReportedNotEmitted()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var level = CreateEnum("Level", module);
        level.RawValueTypeName = "Int";
        level.Cases.Add(CreateCase("low"));
        level.Cases.Add(CreateCase("high"));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelO8rawValueACSgSi_tcfC", failable: true, ("rawValue", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelOyACSicfC", failable: false, ("_", "Swift.Int")));
        level.Methods.Add(CreateInit(level, module, "$s10TestModule5LevelOyACSdcfC", failable: false, ("_", "Swift.Int")));

        var (cs, _, report) = Emit(level, module);

        Assert.DoesNotContain("SBW_TestModule_Level_init_", cs);
        Assert.Equal(2, report.SkippedItems.Count(s => s.ContainingType == "TestModule.Level" && s.Name == "init"
            && s.Reason == SkipReason.DuplicateSignature));
    }

    [Fact]
    public void CaseFactory_TakesASpellableDefaultAsAnOptionalParameter()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var e = CreateEnum("Event", module);
        var setup = CreateCase("setup", ("amount", "Swift.Int"));
        setup.AssociatedValueDefaults = new List<string?> { "100" };
        e.Cases.Add(setup);
        e.Cases.Add(CreateCase("empty"));

        var (cs, _, _) = Emit(e, module);

        Assert.Matches(@"public static unsafe Event Setup\(nint amount = 100\)", cs);
        Assert.DoesNotMatch(@"public static unsafe Event Setup\(\)", cs);
    }

    [Fact]
    public void CaseFactory_GetsAShorterOverloadForADefaultCSharpCannotSpell_LeavingTheValueToSwift()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var e = CreateEnum("Event", module);
        var stamped = CreateCase("stamped", ("label", "Swift.Int"), ("stamp", "Swift.Int"));
        stamped.AssociatedValueDefaults = new List<string?> { null, "Event.defaultStamp" };
        e.Cases.Add(stamped);
        e.Cases.Add(CreateCase("empty"));

        var (cs, swift, _) = Emit(e, module);

        Assert.Matches(@"public static unsafe Event Stamped\(nint label, nint stamp\)", cs);
        Assert.Matches(@"public static unsafe Event Stamped\(nint label\)", cs);
        Assert.Contains("TestModule.Event.stamped(label: label, stamp: stamp)", swift);
        Assert.Contains("TestModule.Event.stamped(label: label)", swift);
        // The two factories call two wrappers.
        var entryPoints = Regex.Matches(cs, "EntryPoint = \"(SBW_TestModule_Event_stamped_[0-9A-F]+)\"")
            .Select(m => m.Groups[1].Value).Distinct().ToList();
        Assert.Equal(2, entryPoints.Count);
    }

    [Fact]
    public void CaseFactory_GetsNoShorterOverloadThatSwiftWouldResolveToASiblingCase()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var e = CreateEnum("Event", module);
        // `case stamped(label: Int, stamp: Int = Event.defaultStamp)` beside `case stamped(label: Int)`:
        // Swift resolves `Event.stamped(label:)` to the second case.
        var stamped = CreateCase("stamped", ("label", "Swift.Int"), ("stamp", "Swift.Int")) with { ParentDecl = e };
        stamped.AssociatedValueDefaults = new List<string?> { null, "Event.defaultStamp" };
        e.Cases.Add(stamped);
        e.Cases.Add(CreateCase("stamped", ("label", "Swift.Int")) with
        {
            ParentDecl = e, MangledName = "$s10TestModule5EventO7stampedyACSi_tcACmFWC",
        });

        var (cs, _, _) = Emit(e, module);

        // Only the sibling's own factory takes the label alone; no shorter form of the first case.
        Assert.Single(Regex.Matches(cs, @"public static unsafe Event Stamped\w*\(nint label\)"));
        Assert.Matches(@"public static unsafe Event Stamped\w*\(nint label, nint stamp\)", cs);
        Assert.DoesNotMatch(@"PInvoke_Stamped\w*_1\(", cs);
    }

    [Theory]
    // Swift resolves `Event.stamped(label: 3)` by type, to the first case, but which shorter calls
    // resolve depends on the sibling's labels, types (an optional differs from its wrapped type in
    // Swift, not in C#) and defaults, so no shorter form is emitted beside a same-named case.
    [InlineData("Swift.Bool", "$s10TestModule5EventO7stampedyACSb_tcACmFWC")]
    [InlineData("Swift.String", "$s10TestModule5EventO7stampedyACSS_tcACmFWC")]
    public void CaseFactory_WithASameNamedSibling_KeepsOnlyItsFullFactory(string siblingType, string siblingMangledName)
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var e = CreateEnum("Event", module);
        var stamped = CreateCase("stamped", ("label", "Swift.Int"), ("stamp", "Swift.Int")) with { ParentDecl = e };
        stamped.AssociatedValueDefaults = new List<string?> { null, "Event.defaultStamp" };
        e.Cases.Add(stamped);
        e.Cases.Add(CreateCase("stamped", ("label", siblingType)) with
        {
            ParentDecl = e, MangledName = siblingMangledName,
        });

        var (cs, _, _) = Emit(e, module);

        Assert.Matches(@"public static unsafe Event Stamped\w*\(nint label, nint stamp\)", cs);
        Assert.DoesNotMatch(@"PInvoke_Stamped\w*_1\(", cs);
    }

    [Fact]
    public void CaseFactory_WithoutDefaults_GetsNoShorterOverload()
    {
        var module = EmitterTestHelpers.CreateEmptyModule("TestModule");
        var e = CreateEnum("Event", module);
        e.Cases.Add(CreateCase("stamped", ("label", "Swift.Int"), ("stamp", "Swift.Int")));
        e.Cases.Add(CreateCase("empty"));

        var (cs, _, _) = Emit(e, module);

        Assert.Matches(@"public static unsafe Event Stamped\(nint label, nint stamp\)", cs);
        Assert.DoesNotMatch(@"Event Stamped\(nint label\)", cs);
    }

    private static (string cs, string swift, BindingReport report) Emit(EnumDecl enumDecl, ModuleDecl module)
    {
        var typeDatabase = CreateTypeDatabase();
        module.Types.Add(enumDecl);
        ReportCollector.Start(module);
        try
        {
            var csOutput = new StringWriter();
            var swiftOutput = new StringWriter();
            var handler = new EnumHandler(new NullLogger<EnumHandler>());
            var env = handler.Marshal(enumDecl, typeDatabase);
            var context = new TypeHandlerContext(null, new(), null, EmissionContext: new ModuleEmissionContext());
            handler.Emit(new CSharpWriter(csOutput), new SwiftWriter(swiftOutput), env, new Conductor(new NullLoggerFactory()), context);
            var report = ReportCollector.Complete();
            Assert.NotNull(report);
            return (csOutput.ToString(), swiftOutput.ToString(), report!);
        }
        finally
        {
            ReportCollector.Reset();
        }
    }

    private static TypeDatabase CreateTypeDatabase()
    {
        var typeDatabase = new TypeDatabase();
        var swiftModule = new ModuleTypeDatabase("Swift", "/usr/lib/swift/libswiftCore.dylib");
        swiftModule.RegisterType(SwiftTypeName.FromModuleQualifiedName("Swift.Int"), new TypeRecord
        {
            CSharpTypeName = CSharpTypeName.NIntType,
            SwiftTypeName = SwiftTypeName.FromModuleQualifiedName("Swift.Int"),
            MetadataAccessor = "$sSiMa",
            Flags = TypeRecordFlags.Frozen,
            Kind = TypeRecordKind.Struct,
        });
        typeDatabase.AddModuleDatabase(swiftModule);
        typeDatabase.AddModuleDatabase(new ModuleTypeDatabase("TestModule", "/tmp/TestModule.dylib"));
        // A companion wrapper library: the @_cdecl routes exist only in this mode.
        typeDatabase.AsyncLibraryName = "TestModuleSwiftBindings";
        return typeDatabase;
    }

    private static EnumDecl CreateEnum(string name, ModuleDecl module) => new()
    {
        Name = name,
        SwiftTypeName = SwiftTypeName.FromModuleQualifiedName($"{module.Name}.{name}"),
        MangledName = $"$s10TestModule{name.Length}{name}ON",
        Cases = new List<EnumCaseDecl>(),
        Properties = new List<PropertyDecl>(),
        Methods = new List<MethodDecl>(),
        Types = new List<TypeDecl>(),
        Operators = new List<OperatorDecl>(),
        Subscripts = new List<SubscriptDecl>(),
        GenericParameters = new List<GenericArgumentDecl>(),
        Conformances = new List<TypeConformance>(),
        ParentDecl = module,
        ModuleDecl = module,
        IsFrozen = false,
        MetadataAccessor = $"$s10TestModule{name.Length}{name}OMa",
    };

    private static EnumCaseDecl CreateCase(string name, params (string Label, string Type)[] values) => new()
    {
        Name = name,
        MangledName = $"$s10TestModule5EventO{name}yA2CmFWC",
        AssociatedValues = values.Select(v => (TypeSpec)new NamedTypeSpec(v.Type) { TypeLabel = v.Label }).ToList(),
        ParentDecl = null,
        ModuleDecl = null,
    };

    private static MethodDecl CreateInit(EnumDecl enumDecl, ModuleDecl module, string mangledName,
        bool failable = false, params (string Label, string Type)[] parameters)
    {
        var signature = new List<ArgumentDecl>
        {
            new()
            {
                SwiftTypeSpec = new NamedTypeSpec($"TestModule.{enumDecl.Name}"),
                Name = string.Empty, PrivateName = string.Empty, IsInOut = false, IsGeneric = false,
                ParentDecl = null, ModuleDecl = module,
            },
        };
        signature.AddRange(parameters.Select(p => new ArgumentDecl
        {
            SwiftTypeSpec = new NamedTypeSpec(p.Type),
            Name = p.Label == "_" ? string.Empty : p.Label,
            PrivateName = p.Label == "_" ? "value" : p.Label,
            IsInOut = false, IsGeneric = false, ParentDecl = null, ModuleDecl = module,
        }));
        return new MethodDecl
        {
            Name = "init",
            MangledName = mangledName,
            MethodType = MethodType.Static,
            IsConstructor = true,
            IsFailable = failable,
            CSSignature = signature,
            GenericParameters = new List<GenericArgumentDecl>(),
            ParentDecl = enumDecl,
            ModuleDecl = module,
            Throws = false,
            IsAsync = false,
            IsSynthesizedAccessor = false,
        };
    }
}
