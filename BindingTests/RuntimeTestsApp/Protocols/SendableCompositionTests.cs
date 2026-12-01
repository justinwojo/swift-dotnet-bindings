// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using System.Reflection;
using RuntimeTestsApp.Infrastructure;
using Swift;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Protocols;

/// <summary>
/// <c>any SendableGreeter &amp; Sendable</c> keeps one protocol once the marker is dropped, so it
/// is <see cref="ISendableGreeter"/> on a property, a parameter and a return, carrying a Swift
/// conformer or a C# implementation through Swift and back. A composition no interface names
/// (an associated-type protocol in it, or a class-bound one) stays <c>object</c>, and the member
/// carries <see cref="UnsupportedSwiftTypeAttribute"/> instead of degrading silently.
/// </summary>
public class SendableCompositionTests : TestBase
{
    public SendableCompositionTests(TestResults results) : base(results) { }

    public void TestCompositionWithMarkerIsTheProtocolInterface()
    {
        var property = typeof(SendableGreeterHolder).GetProperty(nameof(SendableGreeterHolder.Greeter))!;
        AssertTrue(property.PropertyType == typeof(ISendableGreeter),
            $"Greeter is typed {property.PropertyType.FullName}, expected ISendableGreeter");

        var echo = typeof(TestLibFunctions).GetMethod(nameof(TestLibFunctions.EchoSendableGreeter))!;
        AssertTrue(echo.ReturnType == typeof(ISendableGreeter), "EchoSendableGreeter returns ISendableGreeter");
        AssertTrue(echo.GetParameters()[0].ParameterType == typeof(ISendableGreeter), "EchoSendableGreeter takes ISendableGreeter");
        AssertEqual(0, echo.GetCustomAttributes(typeof(UnsupportedSwiftTypeAttribute), inherit: false).Length,
            "A composition that projects as its protocol's interface carries no [UnsupportedSwiftType]");
    }

    public void TestSwiftConformerRoundTrip()
    {
        var made = TestLibFunctions.MakeSendableGreeter(prefix: "Hello");
        AssertEqual("Hello, Ada", made.Greet("Ada"), "A returned Swift conformer dispatches greet(_:)");
        AssertEqual("Hello, Bo", TestLibFunctions.GreetThroughSendable(made, "Bo"),
            "The returned conformer passes back to Swift as a parameter");

        var echoed = TestLibFunctions.EchoSendableGreeter(made);
        AssertEqual("Hello, Cy", echoed.Greet("Cy"), "The conformer survives a parameter-and-return round trip");
    }

    public void TestCSharpImplementationRoundTrip()
    {
        var impl = new CSharpSendableGreeter("Hi");
        AssertEqual("Hi from C#, Ada", TestLibFunctions.GreetThroughSendable(impl, "Ada"),
            "Swift dispatches greet(_:) to the C# implementation");

        var echoed = TestLibFunctions.EchoSendableGreeter(impl);
        AssertEqual("Hi from C#, Bo", echoed.Greet("Bo"),
            "The C# implementation survives a parameter-and-return round trip");
        AssertEqual(2, impl.Calls, "Both greetings ran in the C# implementation");
    }

    public void TestPropertyHoldsBothConformers()
    {
        using var swift = new SwiftSendableGreeter(prefix: "Swift");
        using var holder = new SendableGreeterHolder(greeter: swift);
        AssertEqual("Swift, Ada", holder.Greet("Ada"), "The initializer stores the Swift conformer");
        AssertEqual("Swift, Bo", holder.Greeter.Greet("Bo"), "The property getter returns the Swift conformer");

        var impl = new CSharpSendableGreeter("Managed");
        holder.Greeter = impl;
        AssertEqual("Managed from C#, Cy", holder.Greet("Cy"), "The property setter stores the C# implementation");
        AssertEqual("Managed from C#, Di", holder.Greeter.Greet("Di"), "The getter returns the stored C# implementation");

        var previous = holder.Replace(TestLibFunctions.MakeSendableGreeter(prefix: "Next"));
        AssertEqual("Managed from C#, Ed", previous.Greet("Ed"), "replace(with:) returns the C# implementation it replaced");
        AssertEqual("Next, Fa", holder.Greet("Fa"), "replace(with:) stores the new Swift conformer");
    }

    public void TestUntypedCompositionsAreMarked()
    {
        var labelOf = typeof(UntypedCompositionHolder).GetMethod(nameof(UntypedCompositionHolder.LabelOf))!;
        AssertTrue(labelOf.GetParameters()[0].ParameterType == typeof(object),
            "A composition with an associated-type protocol has no interface and stays object");
        AssertUnsupported(labelOf, "LabelledComposable", "TaggedComposable");

        var classBound = typeof(UntypedCompositionHolder).GetProperty(nameof(UntypedCompositionHolder.ClassBound))!;
        AssertTrue(classBound.PropertyType == typeof(object), "A class-bound composition stays object");
        AssertUnsupported(classBound, "SendableGreeter", "AnyObject");
    }

    private void AssertUnsupported(MemberInfo member, params string[] namedProtocols)
    {
        var attributes = member.GetCustomAttributes(typeof(UnsupportedSwiftTypeAttribute), inherit: false)
            .Cast<UnsupportedSwiftTypeAttribute>()
            .ToArray();
        AssertEqual(1, attributes.Length, $"{member.Name} carries [UnsupportedSwiftType]");
        AssertEqual("Existential type fallback", attributes[0].Reason, $"{member.Name}'s marker names the existential fallback");
        foreach (var name in namedProtocols)
        {
            AssertTrue(attributes[0].SwiftType?.Contains(name) == true,
                $"{member.Name}'s marker names {name} in '{attributes[0].SwiftType}'");
        }
    }

    private sealed class CSharpSendableGreeter : ISendableGreeter
    {
        private readonly string _prefix;

        public CSharpSendableGreeter(string prefix) => _prefix = prefix;

        public int Calls { get; private set; }

        public string Greet(string name)
        {
            Calls++;
            return $"{_prefix} from C#, {name}";
        }
    }
}
