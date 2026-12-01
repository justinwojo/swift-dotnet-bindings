// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using Xunit;

namespace BindingsGeneration.Tests;

public class ProjectionVisitorTests
{
    private static void AssertDispatch(ITypeProjection projection, string expected)
        => Assert.Equal(expected, projection.Accept(new TypeNameCollectorVisitor()));

    [Fact]
    public void Class_DispatchesWithHandleABI()
    {
        var projection = new ClassProjection("Loader");
        AssertDispatch(projection, nameof(ClassProjection));
        Assert.Equal("Loader", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
        Assert.Null(projection.PInvokeAttribute);
        Assert.False(projection.RequiresSwiftWrapper);
        Assert.Equal("Loader", projection.MarshalFromSwiftType);

        var parameter = projection.GetParameterPlan("loader");
        Assert.Equal("global::Swift.Runtime.SwiftHandleGuard.GetLiveArgumentHandle(loader, \"loader\")", parameter.PInvokeExpression);
        Assert.Empty(parameter.SetupStatements);
    }

    [Fact]
    public void Class_IndirectResultUsesClassMarshalling()
    {
        var plan = new ClassProjection("Loader").GetReturnPlan("result", ReturnStrategy.IndirectResult);
        Assert.Contains("MarshalFromSwiftObject<Loader>", plan.PInvokeExpression);
    }

    [Fact]
    public void FrozenWithMemory_DispatchesWithBufferABI()
    {
        var projection = new FrozenWithMemoryProjection("Config");
        AssertDispatch(projection, nameof(FrozenWithMemoryProjection));
        Assert.Equal("Config", projection.PublicType);
        Assert.Equal("Config.Buffer", projection.PInvokeType);
        Assert.False(projection.RequiresSwiftWrapper);
        Assert.Contains("Buffer", projection.GetParameterPlan("config").PInvokeExpression);
        Assert.Contains("Config", projection.GetReturnPlan("result", ReturnStrategy.Direct).PInvokeExpression);
    }

    [Fact]
    public void ObjCRootedClass_DispatchesWithHandleABI()
    {
        var projection = new ObjCRootedClassProjection("UIViewController");
        AssertDispatch(projection, nameof(ObjCRootedClassProjection));
        Assert.Equal("UIViewController", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
        Assert.False(projection.RequiresSwiftWrapper);

        var parameter = projection.GetParameterPlan("vc");
        Assert.Contains("_ptr", parameter.PInvokeExpression);
        Assert.NotEmpty(parameter.SetupStatements);

        var result = projection.GetReturnPlan("result", ReturnStrategy.Direct);
        Assert.Contains("MarshalFromSwiftObject", result.PInvokeExpression);
    }

    [Fact]
    public void Optional_DispatchesWithPointerABI()
    {
        var projection = new OptionalProjection(new BlittableProjection("nint"));
        AssertDispatch(projection, nameof(OptionalProjection));
        Assert.Equal("nint?", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
        Assert.Null(projection.PInvokeAttribute);
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Optional_ClassPublicTypePreservesClassName()
    {
        var projection = new OptionalProjection(new ClassProjection("Loader"));
        Assert.Equal("Loader?", projection.PublicType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Set_DispatchesWithReadOnlyPublicTypeInBothDirections(bool isParameter)
    {
        var projection = new SetProjection(new BlittableProjection("nint"), isParameter);
        AssertDispatch(projection, nameof(SetProjection));
        Assert.Equal("IReadOnlySet<nint>", projection.PublicType);
        Assert.Equal("IntPtr", projection.PInvokeType);
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Dictionary_DispatchesWithoutAWrapper()
    {
        var projection = new DictionaryProjection(new StringProjection(), new BlittableProjection("nint"), isParameter: true);
        AssertDispatch(projection, nameof(DictionaryProjection));
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Tuple_DispatchesWithoutAWrapper()
    {
        var projection = new TupleProjection(new ITypeProjection[] { new BlittableProjection("nint"), new BoolProjection() });
        AssertDispatch(projection, nameof(TupleProjection));
        Assert.Contains("nint", projection.PublicType);
        Assert.Contains("bool", projection.PublicType);
        Assert.Contains("ValueTuple", projection.PInvokeType);
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Async_DispatchesWithVoidABIAndAWrapper()
    {
        var projection = new AsyncProjection(null, throws: false, callbackPrefix: null);
        AssertDispatch(projection, nameof(AsyncProjection));
        Assert.Equal("global::System.Threading.Tasks.Task", projection.PublicType);
        Assert.Equal("void", projection.PInvokeType);
        Assert.True(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Array_DispatchesWithSwiftArrayCarrier()
    {
        var projection = new ArrayProjection(new BlittableProjection("nint"), isParameter: true);
        AssertDispatch(projection, nameof(ArrayProjection));
        Assert.Contains("SwiftArray", projection.ContainerTypeName);
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Existential_DispatchesWithContainerABI()
    {
        var projection = new ExistentialProjection("ExistentialContainer1", "AnyError", proxyClassName: null);
        AssertDispatch(projection, nameof(ExistentialProjection));
        Assert.Equal("AnyError", projection.PublicType);
        Assert.Equal("ExistentialContainer1", projection.PInvokeType);
        Assert.False(projection.RequiresSwiftWrapper);
    }

    [Fact]
    public void Closure_DispatchesWithClosureDataABI()
    {
        var projection = new ClosureProjection(
            argProjections: Array.Empty<ITypeProjection>(), returnProjection: null,
            isEscaping: true, throws: false, isAsync: false, callbackName: "callback");
        AssertDispatch(projection, nameof(ClosureProjection));
        Assert.Equal("global::System.Action", projection.PublicType);
        Assert.Equal("SwiftClosureData", projection.PInvokeType);
    }

    #region Visitor dispatch verifies exhaustive coverage

    /// <summary>
    /// Visitor that returns the projection type name — verifies Accept() dispatches correctly.
    /// </summary>
    internal class TypeNameCollectorVisitor : IProjectionVisitor<string>
    {
        public string Visit(StringProjection p) => "StringProjection";
        public string Visit(BlittableProjection p) => "BlittableProjection";
        public string Visit(BoolProjection p) => "BoolProjection";
        public string Visit(SimpleEnumProjection p) => "SimpleEnumProjection";
        public string Visit(ClassProjection p) => "ClassProjection";
        public string Visit(NonFrozenStructProjection p) => "NonFrozenStructProjection";
        public string Visit(FrozenWithMemoryProjection p) => "FrozenWithMemoryProjection";
        public string Visit(ArrayProjection p) => "ArrayProjection";
        public string Visit(DictionaryProjection p) => "DictionaryProjection";
        public string Visit(SetProjection p) => "SetProjection";
        public string Visit(DataProjection p) => "DataProjection";
        public string Visit(OptionalProjection p) => "OptionalProjection";
        public string Visit(ExistentialProjection p) => "ExistentialProjection";
        public string Visit(ClosureProjection p) => "ClosureProjection";
        public string Visit(AsyncProjection p) => "AsyncProjection";
        public string Visit(ObjCBridgedProjection p) => "ObjCBridgedProjection";
        public string Visit(ObjCBridgeableProjection p) => "ObjCBridgeableProjection";
        public string Visit(ObjCRootedClassProjection p) => "ObjCRootedClassProjection";
        public string Visit(NativeRemappedProjection p) => "NativeRemappedProjection";
        public string Visit(TupleProjection p) => "TupleProjection";
        public string Visit(DateProjection p) => "DateProjection";
        public string Visit(ResultProjection p) => "ResultProjection";
        public string Visit(KeyPathProjection p) => "KeyPathProjection";
    }

    #endregion
}
