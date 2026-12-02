// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System;
using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// How a generated proxy tells a C# implementation of a Swift-defaulted requirement from the
/// interface's default body. The interfaces here live in this assembly, as a binding's own do.
/// </summary>
public class DefaultedRequirementProbesTests
{
    public interface IDefaulted
    {
        int Value => throw new NotSupportedException("interface default");
        void Ping() { }
    }

    private delegate int ValueProbe();
    private delegate void PingProbe();

    private static readonly DefaultedRequirementProbes<IDefaulted> Probes = new(new Func<IDefaulted, Delegate?>?[]
    {
        static implementation => Delegate.CreateDelegate(typeof(ValueProbe), implementation, typeof(IDefaulted).GetProperty(nameof(IDefaulted.Value))!.GetMethod!),
        static implementation => (PingProbe)implementation.Ping,
        null,
    });

    private sealed class Omits : IDefaulted { }

    private sealed class Implements : IDefaulted
    {
        public int Value => 7;
        public void Ping() { }
    }

    /// <summary>An app's own interface that supplies the member for the binding's interface.</summary>
    public interface IAppDerived : IDefaulted
    {
        int IDefaulted.Value => 9;
    }

    private sealed class ThroughDerivedInterface : IAppDerived { }

    [Fact]
    public void OmittedMember_IsNotImplemented_AndImplementedMemberIs()
    {
        Assert.False(Probes.IsImplemented(new Omits(), 0));
        Assert.False(Probes.IsImplemented(new Omits(), 1));
        Assert.True(Probes.IsImplemented(new Implements(), 0));
        Assert.True(Probes.IsImplemented(new Implements(), 1));
    }

    [Fact]
    public void DefaultOnAnInterfaceExtendingTheBindingInterface_IsAnImplementation()
    {
        // The same assembly holds both interfaces, as it does when an SDK-direct app compiles its
        // own interfaces into the binding. Only the binding interface's own default is "omitted".
        Assert.True(Probes.IsImplemented(new ThroughDerivedInterface(), 0));
        Assert.False(Probes.IsImplemented(new ThroughDerivedInterface(), 1));
    }

    [Fact]
    public void ThrowIfNotImplemented_RefusesOnlyAnOmittedDeclaredMember()
    {
        var refused = Assert.Throws<NotSupportedException>(() => Probes.ThrowIfNotImplemented(new Omits(), 0, "Value"));
        Assert.Contains("IDefaulted.Value", refused.Message);
        Probes.ThrowIfNotImplemented(new Implements(), 0, "Value");
        // A null probe is a member the interface does not declare, and an ordinal past the set is
        // read as implemented: neither refuses.
        Probes.ThrowIfNotImplemented(new Omits(), 2, "Undeclared");
        Probes.ThrowIfNotImplemented(new Omits(), 5, "OutOfRange");
        Assert.True(Probes.IsImplemented(new Omits(), 5));
    }

    [Fact]
    public void ThrowIfAnyNotImplemented_NamesTheFirstOmittedMember()
    {
        var names = new string?[] { "Value", "Ping", null };
        var refused = Assert.Throws<NotSupportedException>(() => Probes.ThrowIfAnyNotImplemented(new Omits(), names));
        Assert.Contains("IDefaulted.Value", refused.Message);
        Probes.ThrowIfAnyNotImplemented(new Implements(), names);
    }

    /// <summary>
    /// A delegate created from the interface member's <see cref="System.Reflection.MethodInfo"/> can
    /// report that interface member from <see cref="Delegate.Method"/> while it dispatches to the
    /// implementation's own member (.NET 11 CoreCLR does, on every engine). These probes reproduce
    /// that report on the host's runtime too: each binds the interface's default body on an object
    /// that omits the member, so the delegate names the interface member whatever the implementation
    /// is. The answer must come from what the implementation's type dispatches the member to.
    /// </summary>
    private static readonly DefaultedRequirementProbes<IDefaulted> InterfaceNamingProbes = new(new Func<IDefaulted, Delegate?>?[]
    {
        static _ => Delegate.CreateDelegate(typeof(ValueProbe), new Omits(), typeof(IDefaulted).GetProperty(nameof(IDefaulted.Value))!.GetMethod!),
        static _ => (PingProbe)((IDefaulted)new Omits()).Ping,
    });

    private sealed class ExplicitValue : IDefaulted
    {
        int IDefaulted.Value => 11;
    }

    private class BasePing : IDefaulted
    {
        public virtual void Ping() { }
    }

    private sealed class InheritsPing : BasePing { }

    [Fact]
    public void ProbeNamingTheInterfaceMember_IsAnsweredByTheImplementationsDispatch()
    {
        // Precondition: the probe's delegate names the interface member, not the implementation's.
        Assert.Equal(typeof(IDefaulted), InterfaceNamingProbesValue().Method.DeclaringType);

        Assert.True(InterfaceNamingProbes.IsImplemented(new Implements(), 0), "implicit property implementation");
        Assert.True(InterfaceNamingProbes.IsImplemented(new Implements(), 1), "implicit method implementation");
        Assert.True(InterfaceNamingProbes.IsImplemented(new ExplicitValue(), 0), "explicit property implementation");
        Assert.False(InterfaceNamingProbes.IsImplemented(new ExplicitValue(), 1), "omitted method beside an explicit property");
        Assert.True(InterfaceNamingProbes.IsImplemented(new InheritsPing(), 1), "a base class's implementation");
        Assert.False(InterfaceNamingProbes.IsImplemented(new InheritsPing(), 0), "omitted property beside an inherited method");
        Assert.True(InterfaceNamingProbes.IsImplemented(new ThroughDerivedInterface(), 0), "a default on an app interface extending the binding's");
        Assert.False(InterfaceNamingProbes.IsImplemented(new ThroughDerivedInterface(), 1), "the binding interface's own default");
        Assert.False(InterfaceNamingProbes.IsImplemented(new Omits(), 0), "omitted property");
        Assert.False(InterfaceNamingProbes.IsImplemented(new Omits(), 1), "omitted method");
        InterfaceNamingProbes.ThrowIfNotImplemented(new ExplicitValue(), 0, "Value");
        Assert.Throws<NotSupportedException>(() => InterfaceNamingProbes.ThrowIfNotImplemented(new Omits(), 0, "Value"));
    }

    private static Delegate InterfaceNamingProbesValue() =>
        Delegate.CreateDelegate(typeof(ValueProbe), new Omits(), typeof(IDefaulted).GetProperty(nameof(IDefaulted.Value))!.GetMethod!);

    /// <summary>A parent interface whose binding registers its refusal, as another module's would.</summary>
    public interface IRegisteredParent
    {
        int Value => throw new NotSupportedException("interface default");
    }

    private sealed class OmitsRegistered : IRegisteredParent { }

    private sealed class ImplementsRegistered : IRegisteredParent
    {
        public int Value => 3;
    }

    /// <summary>A parent interface whose binding registers nothing (no proxy, or an older binding).</summary>
    public interface IUnregisteredParent
    {
        int Value => throw new NotSupportedException("interface default");
    }

    private sealed class OmitsUnregistered : IUnregisteredParent { }

    [Fact]
    public void InheritedRefusal_RunsTheParentsRegisteredRefusal()
    {
        var probes = new DefaultedRequirementProbes<IRegisteredParent>(new Func<IRegisteredParent, Delegate?>?[]
        {
            static implementation => Delegate.CreateDelegate(typeof(ValueProbe), implementation,
                typeof(IRegisteredParent).GetProperty(nameof(IRegisteredParent.Value))!.GetMethod!),
        });
        InheritedDefaultsRefusal.Register<IRegisteredParent>(
            implementation => probes.ThrowIfAnyNotImplemented(implementation, new string?[] { "Value" }));

        var refused = Assert.Throws<NotSupportedException>(
            () => InheritedDefaultsRefusal.Refuse<IRegisteredParent>(new OmitsRegistered()));
        Assert.Contains("IRegisteredParent.Value", refused.Message);
        InheritedDefaultsRefusal.Refuse<IRegisteredParent>(new ImplementsRegistered());
    }

    [Fact]
    public void InheritedRefusal_WithNoRegistration_AcceptsTheImplementation()
    {
        InheritedDefaultsRefusal.Refuse<IUnregisteredParent>(new OmitsUnregistered());
        InheritedDefaultsRefusal.Refuse<IUnregisteredParent>(new OmitsUnregistered());
    }
}
