// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using Swift.Runtime;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Marshalling;

/// <summary>
/// Tests enum construction, raw values, associated values and wrapper returns.
/// </summary>
public class EnumMarshallingTests : TestBase
{
    public EnumMarshallingTests(TestResults results) : base(results) { }

    public void TestDirectionCaseConstruction()
    {
        AssertEqual(0, (int)Direction.North, "Direction.North ordinal");
        AssertEqual(1, (int)Direction.South, "Direction.South ordinal");
        AssertEqual(2, (int)Direction.East, "Direction.East ordinal");
        AssertEqual(3, (int)Direction.West, "Direction.West ordinal");

        AssertTrue(TestLibFunctions.IsHorizontal(Direction.East), "IsHorizontal(East) returns true");
        AssertFalse(TestLibFunctions.IsHorizontal(Direction.North), "IsHorizontal(North) returns false");
        AssertEqual(Direction.South, Direction.North.Opposite(), "Direction.North.Opposite()");
        AssertEqual(Direction.West, Direction.East.Opposite(), "Direction.East.Opposite()");
    }

    public void TestColorCaseConstruction()
    {
        AssertEqual(0, (int)Color.Red, "Color.Red raw value");
        AssertEqual(1, (int)Color.Green, "Color.Green raw value");
        AssertEqual(2, (int)Color.Blue, "Color.Blue raw value");
        AssertEqual(3, (int)Color.Alpha, "Color.Alpha raw value");
        AssertEqual(Color.Red, TestLibFunctions.ColorForIndex(0), "ColorForIndex(0) returns Red");
        AssertEqual(Color.Green, TestLibFunctions.ColorForIndex(1), "ColorForIndex(1) returns Green");
    }

    public void TestStatusCodeFromRawValue()
    {
        var cases = new[]
        {
            (StatusCode.Ok, StatusCode.CaseTag.Ok, "OK"),
            (StatusCode.NotFound, StatusCode.CaseTag.NotFound, "NOT_FOUND"),
            (StatusCode.Error, StatusCode.CaseTag.Error, "ERROR"),
            (StatusCode.Timeout, StatusCode.CaseTag.Timeout, "TIMEOUT")
        };
        foreach (var (value, tag, rawValue) in cases)
        {
            AssertEqual(tag, value.Tag, $"StatusCode {rawValue} case tag");
            AssertEqual(rawValue, value.RawValue.ToString(), $"StatusCode {rawValue} raw value");
        }

        using var ok = StatusCode.FromRawValue("OK");
        AssertNotNull(ok, "StatusCode.FromRawValue(OK) returns a value");
        AssertEqual(StatusCode.CaseTag.Ok, ok!.Tag, "StatusCode.FromRawValue(OK) tag");
        AssertEqual("OK", ok.RawValue.ToString(), "StatusCode.FromRawValue(OK) raw value");

        using var timeout = StatusCode.FromRawValue("TIMEOUT");
        AssertNotNull(timeout, "StatusCode.FromRawValue(TIMEOUT) returns a value");
        AssertEqual(StatusCode.CaseTag.Timeout, timeout!.Tag, "StatusCode.FromRawValue(TIMEOUT) tag");
        AssertEqual("TIMEOUT", timeout.RawValue.ToString(), "StatusCode.FromRawValue(TIMEOUT) raw value");

        AssertNull(StatusCode.FromRawValue("INVALID"), "StatusCode.FromRawValue(INVALID) returns null");
    }

    public void TestShapeCaseCreation()
    {
        using var circle = Shape.Circle(5.0);
        using var rectangle = Shape.Rectangle(10.0, 20.0);
        using var point = Shape.Point(new FrozenPoint { X = 1.0, Y = 2.0 });
        var empty = Shape.Empty;

        var circleTag = circle.Tag;
        var rectangleTag = rectangle.Tag;
        var pointTag = point.Tag;
        var emptyTag = empty.Tag;
        AssertEqual(Shape.CaseTag.Circle, circleTag, "Shape.Circle(5) case tag");
        AssertEqual(Shape.CaseTag.Rectangle, rectangleTag, "Shape.Rectangle(10, 20) case tag");
        AssertEqual(Shape.CaseTag.Point, pointTag, "Shape.Point(1, 2) case tag");
        AssertEqual(Shape.CaseTag.Empty, emptyTag, "Shape.Empty case tag");
        AssertEqual(4, new[] { circleTag, rectangleTag, pointTag, emptyTag }.Distinct().Count(),
            "Shape.Circle, Rectangle, Point and Empty have distinct tags");

        AssertTrue(rectangle.TryGetRectangle(out var width, out var height),
            "Shape.Rectangle(10, 20).TryGetRectangle succeeds");
        AssertEqual(10.0, width, "Shape.Rectangle(10, 20) extracted width");
        AssertEqual(20.0, height, "Shape.Rectangle(10, 20) extracted height");

        AssertFalse(circle.TryGetRectangle(out width, out height), "Shape.Circle(5).TryGetRectangle fails");
        AssertEqual(0.0, width, "Shape.Circle(5).TryGetRectangle defaults width");
        AssertEqual(0.0, height, "Shape.Circle(5).TryGetRectangle defaults height");
    }

    public void TestEnumPropertyHolder_GetCurrentShape()
    {
        using (var circle = Shape.Circle(5.0))
        using (var holder = new EnumPropertyHolder(circle))
        {
            using var initial = holder.CurrentShape;
            AssertEqual(Shape.CaseTag.Circle, initial.Tag, "EnumPropertyHolder(Circle).CurrentShape initial tag");

            using var rectangle = Shape.Rectangle(3.0, 4.0);
            holder.CurrentShape = rectangle;
            using var updated = holder.CurrentShape;
            AssertEqual(Shape.CaseTag.Rectangle, updated.Tag, "EnumPropertyHolder.CurrentShape updated Rectangle tag");
        }

        using var emptyHolder = new EnumPropertyHolder(Shape.Empty);
        using var empty = emptyHolder.GetShape();
        AssertEqual(Shape.CaseTag.Empty, empty.Tag, "EnumPropertyHolder(Empty).GetShape() tag");
    }

    public void TestEnumPropertyHolder_SetOptionalShape()
    {
        using var holder = new EnumPropertyHolder(Shape.Empty);
        AssertNull(holder.OptionalShape, "EnumPropertyHolder(Empty).OptionalShape initially returns null");

        using var circle = Shape.Circle(3.0);
        holder.OptionalShape = circle;
        using var optionalCircle = holder.OptionalShape;
        AssertNotNull(optionalCircle, "EnumPropertyHolder.OptionalShape returns a value after setting Circle(3)");
        AssertEqual(Shape.CaseTag.Circle, optionalCircle!.Tag, "EnumPropertyHolder.OptionalShape set to Circle(3) tag");
    }

    public void TestEnumPropertyHolder_ClearOptionalShape()
    {
        using var holder = new EnumPropertyHolder(Shape.Empty);
        using var rectangle = Shape.Rectangle(5.0, 10.0);
        holder.OptionalShape = rectangle;
        using var optionalRectangle = holder.OptionalShape;
        AssertNotNull(optionalRectangle, "EnumPropertyHolder.OptionalShape returns a value after setting Rectangle(5, 10)");

        holder.OptionalShape = null;
        AssertNull(holder.OptionalShape, "EnumPropertyHolder.OptionalShape returns null after clearing Rectangle(5, 10)");
    }

    public void TestOrderContainerCreation()
    {
        using var order = TestLibFunctions.CreateOrder("ORD-001", "order_pending");
        AssertNotNull(order, "CreateOrder(ORD-001, order_pending) returns an order");
        AssertEqual("order_pending", TestLibFunctions.GetOrderStatusRaw(order!), "GetOrderStatusRaw(ORD-001)");

        // The status property shadows the nested type, so the enum is projected as StatusKind.
        foreach (var rawValue in new[] { "order_pending", "order_processing", "order_shipped", "order_delivered", "order_cancelled" })
        {
            using var status = OrderContainer.StatusKind.FromRawValue(rawValue);
            AssertNotNull(status, $"OrderContainer.StatusKind.FromRawValue({rawValue}) returns a value");
            AssertEqual(rawValue, status!.RawValue.ToString(), $"OrderContainer.StatusKind {rawValue} raw value");
        }

        AssertNull(OrderContainer.StatusKind.FromRawValue("bogus"), "OrderContainer.StatusKind.FromRawValue(bogus) returns null");
        AssertNull(OrderContainer.StatusKind.FromRawValue("pending"), "OrderContainer.StatusKind.FromRawValue(pending) returns null for the case name");
    }

    public void TestPaymentContainerCreation()
    {
        using var payment = TestLibFunctions.CreatePayment("PAY-001", "payment_authorized");
        AssertNotNull(payment, "CreatePayment(PAY-001, payment_authorized) returns a payment");
        AssertEqual("payment_authorized", TestLibFunctions.GetPaymentStatusRaw(payment!), "GetPaymentStatusRaw(PAY-001)");

        foreach (var rawValue in new[] { "payment_pending", "payment_authorized", "payment_captured", "payment_refunded", "payment_failed" })
        {
            using var status = PaymentContainer.StatusKind.FromRawValue(rawValue);
            AssertNotNull(status, $"PaymentContainer.StatusKind.FromRawValue({rawValue}) returns a value");
            AssertEqual(rawValue, status!.RawValue.ToString(), $"PaymentContainer.StatusKind {rawValue} raw value");
        }
    }

    public void TestHttpMethodFromRawValue()
    {
        foreach (var rawValue in new[] { "GET", "POST", "PUT", "DELETE", "PATCH" })
        {
            using var method = NetworkConfig.HttpMethod.FromRawValue(rawValue);
            AssertNotNull(method, $"NetworkConfig.HttpMethod.FromRawValue({rawValue}) returns a value");
            AssertEqual(rawValue, method!.RawValue.ToString(), $"NetworkConfig.HttpMethod {rawValue} raw value");
        }

        foreach (var rawValue in new[] { "application/json", "application/xml", "multipart/form-data", "text/plain" })
        {
            using var contentType = NetworkConfig.ContentTypeKind.FromRawValue(rawValue);
            AssertNotNull(contentType, $"NetworkConfig.ContentTypeKind.FromRawValue({rawValue}) returns a value");
            AssertEqual(rawValue, contentType!.RawValue.ToString(), $"NetworkConfig.ContentTypeKind {rawValue} raw value");
        }
    }

    public void TestMediaSourceSingle()
    {
        using (var single = MediaSource.Single("track1"))
        {
            AssertEqual(MediaSource.CaseTag.Single, single.Tag, "MediaSource.Single(track1) case tag");
            AssertEqual("Single: track1", TestLibFunctions.DescribeMediaSource(single), "DescribeMediaSource(Single(track1))");
        }

        using (var playlist = MediaSource.Playlist(new[] { "a", "b", "c" }))
        {
            AssertEqual(MediaSource.CaseTag.Playlist, playlist.Tag, "MediaSource.Playlist(a, b, c) case tag");
            AssertEqual("Playlist: a, b, c", TestLibFunctions.DescribeMediaSource(playlist), "DescribeMediaSource(Playlist(a, b, c))");
        }

        var empty = MediaSource.Empty;
        AssertEqual(MediaSource.CaseTag.Empty, empty.Tag, "MediaSource.Empty case tag");
        AssertEqual("Empty", TestLibFunctions.DescribeMediaSource(empty), "DescribeMediaSource(Empty)");

        using (var single = MediaSource.Single("hello"))
        {
            AssertTrue(single.TryGetSingle(out var name), "MediaSource.Single(hello).TryGetSingle succeeds");
            AssertEqual("hello", name, "MediaSource.Single(hello) extracted name");
        }

        using (var playlist = MediaSource.Playlist(new[] { "x", "y" }))
        {
            AssertTrue(playlist.TryGetPlaylist(out var names), "MediaSource.Playlist(x, y).TryGetPlaylist succeeds");
            AssertEqual(2, names!.Count, "MediaSource.Playlist(x, y) extracted count");
            AssertEqual("x", names[0], "MediaSource.Playlist(x, y) extracted first name");
            AssertEqual("y", names[1], "MediaSource.Playlist(x, y) extracted second name");
        }
    }

    public void TestAnimationSourceLocal()
    {
        using (var local = AnimationSource.Local("/path/anim.json"))
        {
            AssertEqual(AnimationSource.CaseTag.Local, local.Tag, "AnimationSource.Local case tag");
            AssertEqual("Local: /path/anim.json", TestLibFunctions.DescribeAnimationSource(local),
                "DescribeAnimationSource(Local(/path/anim.json))");
        }

        using var remote = AnimationSource.Remote("https://cdn.example.com/anim.json");
        AssertEqual(AnimationSource.CaseTag.Remote, remote.Tag, "AnimationSource.Remote case tag");
        AssertEqual("Remote: https://cdn.example.com/anim.json", TestLibFunctions.DescribeAnimationSource(remote),
            "DescribeAnimationSource(Remote(https://cdn.example.com/anim.json))");
    }

    public void TestDataValueInteger()
    {
        using (var integer = DataValue.Integer(42))
        {
            AssertEqual(DataValue.CaseTag.Integer, integer.Tag, "DataValue.Integer(42) case tag");
            AssertEqual("Int:42", TestLibFunctions.DescribeDataValue(integer), "DescribeDataValue(Integer(42))");
        }

        using (var floating = DataValue.Floating(3.14))
        {
            AssertEqual(DataValue.CaseTag.Floating, floating.Tag, "DataValue.Floating(3.14) case tag");
            AssertTrue(TestLibFunctions.DescribeDataValue(floating).StartsWith("Float:3.14"),
                "DescribeDataValue(Floating(3.14)) starts with Float:3.14");
        }

        using (var text = DataValue.Text("hello"))
        {
            AssertEqual(DataValue.CaseTag.Text, text.Tag, "DataValue.Text(hello) case tag");
            AssertEqual("Text:hello", TestLibFunctions.DescribeDataValue(text), "DescribeDataValue(Text(hello))");
        }

        using (var flag = DataValue.Flag(true))
        {
            AssertEqual(DataValue.CaseTag.Flag, flag.Tag, "DataValue.Flag(true) case tag");
            AssertEqual("Bool:true", TestLibFunctions.DescribeDataValue(flag), "DescribeDataValue(Flag(true))");
        }

        var nothing = DataValue.Nothing;
        AssertEqual(DataValue.CaseTag.Nothing, nothing.Tag, "DataValue.Nothing case tag");
        AssertEqual("Null", TestLibFunctions.DescribeDataValue(nothing), "DescribeDataValue(Nothing)");
    }

    public void TestMathUtilsFactorial()
    {
        AssertEqual(120, MathUtils.Factorial(5), "MathUtils.Factorial(5)");

        var counter = new MathUtils.Counter(10);
        AssertEqual(10, counter.Count, "MathUtils.Counter(10).Count");
        AssertEqual("Count: 10", counter.GetDescribe(), "MathUtils.Counter(10).GetDescribe()");
    }

    public void TestPaymentOutcomePaidTryGet()
    {
        using (var paid = TestLibFunctions.MakePaidOutcomeString("abc"))
        {
            AssertTrue(paid.TryGetPaid(out var signed), "PaymentOutcome.Paid(abc).TryGetPaid succeeds");
            AssertEqual("abc", signed!.ToString(), "PaymentOutcome.Paid(abc) extracted signed payload");
        }

        using (var unpaid = TestLibFunctions.MakeUnpaidOutcomeString("xyz", PaymentError.Declined))
        {
            AssertTrue(unpaid.TryGetUnpaid(out var signed, out var error), "PaymentOutcome.Unpaid(xyz, Declined).TryGetUnpaid succeeds");
            AssertEqual("xyz", signed!.ToString(), "PaymentOutcome.Unpaid(xyz, Declined) extracted signed payload");
            AssertEqual(PaymentError.Declined, error, "PaymentOutcome.Unpaid(xyz, Declined) extracted error");
        }

        using var wrongCase = TestLibFunctions.MakePaidOutcomeString("a");
        AssertFalse(wrongCase.TryGetUnpaid(out _, out _), "PaymentOutcome.Paid(a).TryGetUnpaid fails");
    }

    // The native thunk and each C wrapper transport the declaration ordinal for a String-raw enum.
    public void TestStringRawEnumReturnFromThunkMethod()
    {
        using var selector = new TransferModeSelector("fast");
        AssertEqual(TransferMode.Fast, selector.Pick(true), "Pick(true) returns Fast");
        AssertEqual(TransferMode.Slow, selector.Pick(false), "Pick(false) returns Slow");
    }

    public void TestStringRawEnumReturnFromThrowingWrapperMethod()
    {
        // The inout parameter forces the throwing method through the C wrapper.
        using (var selector = new TransferModeSelector("slow"))
        {
            int attempts = 0;
            AssertEqual(TransferMode.Fast, selector.PickChecked(ref attempts, true), "PickChecked(true) returns Fast");
            AssertEqual(1, attempts, "PickChecked(true) writes back the first attempt");
            AssertEqual(TransferMode.Slow, selector.PickChecked(ref attempts, false), "PickChecked(false) returns Slow");
            AssertEqual(2, attempts, "PickChecked(false) writes back the second attempt");
        }

        using var unavailable = new TransferModeSelector("unrecognized");
        int failedAttempts = 0;
        try
        {
            _ = unavailable.PickChecked(ref failedAttempts, true);
        }
        catch (SwiftException<TransferModeError> error)
        {
            AssertEqual(TransferModeError.Unavailable, error.Error, "PickChecked(true) with an unrecognized fallback: Swift error case");
            AssertEqual(1, failedAttempts, "PickChecked(true) with an unrecognized fallback writes back the attempt before throwing");
            return;
        }
        throw new AssertionException("PickChecked(true) with an unrecognized fallback: expected TransferModeError.Unavailable");
    }

    public void TestStringRawEnumReturnFromPropertyWrapperGetter()
    {
        using var slow = new TransferModeBox("slow");
        AssertEqual(TransferMode.Slow, slow.Preferred, "TransferModeBox(slow).Preferred");

        using var fast = new TransferModeBox("fast");
        AssertEqual(TransferMode.Fast, fast.Preferred, "TransferModeBox(fast).Preferred");

        using var unknown = new TransferModeBox("nope");
        AssertEqual(TransferMode.Idle, unknown.Preferred, "TransferModeBox(nope).Preferred falls back to Idle");
    }

    public void TestStringRawEnumReturnFromThrowingPropertyWrapperGetter()
    {
        using (var fast = new TransferModeBox("fast"))
        {
            AssertEqual(TransferMode.Fast, fast.Validated, "TransferModeBox(fast).Validated succeeds");
        }

        using var unknown = new TransferModeBox("nope");
        try
        {
            _ = unknown.Validated;
        }
        catch (SwiftException<TransferModeError> error)
        {
            AssertEqual(TransferModeError.Unavailable, error.Error, "TransferModeBox(nope).Validated: Swift error case");
            return;
        }
        throw new AssertionException("TransferModeBox(nope).Validated: expected TransferModeError.Unavailable");
    }

    public void TestStringRawEnumOrdinalMatchesDeclarationOrder()
    {
        AssertEqual(0, (int)TransferMode.Fast, "TransferMode.Fast ordinal");
        AssertEqual(1, (int)TransferMode.Slow, "TransferMode.Slow ordinal");
        AssertEqual(2, (int)TransferMode.Idle, "TransferMode.Idle ordinal");
        AssertEqual("slow", TransferMode.Slow.ToRawValue(), "TransferMode.Slow raw value off the wire");
    }
}
