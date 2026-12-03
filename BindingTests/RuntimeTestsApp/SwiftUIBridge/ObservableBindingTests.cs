// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

#if SWIFTUI_BRIDGE

using System.ComponentModel;
using RuntimeTestsApp.Infrastructure;

namespace RuntimeTestsApp.SwiftUIBridge;

/// <summary>
/// Tests for observable binding: INotifyPropertyChanged ViewModel auto-dispatches
/// property changes to Swift state updates.
/// </summary>
public class ObservableBindingTests : TestBase
{
    public ObservableBindingTests(TestResults results) : base(results) { }

    public void TestBindTo_PropertyChange_DispatchesToSwift()
    {
        using var session = SwiftBindingsTestLib.UpdatableCounterViewSession.Create(count: 0, label: "Start");
        var vm = new CounterViewModel { Count = 0, Label = "Start" };
        session.BindTo(vm);

        vm.Count = 42;
        Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.2));
        AssertEqual(42, BridgeTestHelpers.UpdatableCounterView_GetCount(session.Handle), "BindTo count change: count reaches Swift");
        AssertEqual(5, BridgeTestHelpers.UpdatableCounterView_GetLabelLength(session.Handle), "BindTo count change: label stays intact");

        vm.Label = "new label";
        Foundation.NSRunLoop.Current.RunUntil(Foundation.NSDate.FromTimeIntervalSinceNow(0.2));
        AssertEqual(9, BridgeTestHelpers.UpdatableCounterView_GetLabelLength(session.Handle), "BindTo label change: label reaches Swift");
        AssertEqual(42, BridgeTestHelpers.UpdatableCounterView_GetCount(session.Handle), "BindTo label change: count stays intact");
    }

    public void TestUnbind_StopsDispatching()
    {
        var session = SwiftBindingsTestLib.UpdatableCounterViewSession.Create(
            count: 0, label: "test");

        var vm = new CounterViewModel { Count = 0, Label = "test" };
        session.BindTo(vm);

        // Update via binding
        vm.Count = 10;
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.2));
        var count = BridgeTestHelpers.UpdatableCounterView_GetCount(session.Handle);
        AssertEqual(10, count, "Unbind: bound update works");

        // Unbind, then change — should NOT dispatch
        session.Unbind();
        vm.Count = 99;
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.2));
        count = BridgeTestHelpers.UpdatableCounterView_GetCount(session.Handle);
        AssertEqual(10, count, "Unbind: no dispatch after unbind");

        session.Dispose();
        TestLogger.Info("Unbind stops dispatching: passed");
    }

    public void TestDispose_NoCrashOnSubsequentVmChanges()
    {
        var session = SwiftBindingsTestLib.UpdatableCounterViewSession.Create(
            count: 0, label: "test");

        var vm = new CounterViewModel { Count = 0, Label = "test" };
        session.BindTo(vm);

        // Dispose should call Unbind
        session.Dispose();

        // Changing VM after dispose should NOT crash (handler was unsubscribed)
        vm.Count = 100;
        vm.Label = "after dispose";
        Foundation.NSRunLoop.Current.RunUntil((Foundation.NSDate)Foundation.NSDate.Now.AddSeconds(0.1));

        // If we get here, no crash occurred
        TestLogger.Info("Dispose + VM changes no crash: passed");
    }

    /// <summary>
    /// Dispose unbinds the view model, which runs its PropertyChanged remove accessor; this one
    /// disposes the session again from inside it. The session used to mark itself disposed only
    /// after unbinding, so the re-entered Dispose unbound a second time and freed the session, and
    /// the outer Dispose then freed it again. Now the first Dispose claims the release before it
    /// unbinds, and the re-entered one returns at once.
    /// </summary>
    public void TestDispose_ReenteredFromUnbind_UnbindsAndFreesOnce()
    {
        var session = SwiftBindingsTestLib.UpdatableCounterViewSession.Create(count: 0, label: "test");
        var vm = new ReentrantDisposeViewModel();
        session.BindTo(vm);
        vm.OnRemove = () => session.Dispose();

        session.Dispose();

        AssertEqual(1, vm.Subscribes, "BindTo subscribed once");
        AssertEqual(1, vm.Unsubscribes, "the re-entered Dispose did not unbind again");
        AssertThrows<ObjectDisposedException>(() => _ = session.Handle, "the session is disposed");
        session.Dispose();
        AssertEqual(1, vm.Unsubscribes, "a later Dispose does nothing");
    }
}

/// <summary>A view model whose PropertyChanged remove accessor runs a callback, once.</summary>
public class ReentrantDisposeViewModel : INotifyPropertyChanged
{
    private PropertyChangedEventHandler? _handlers;

    public int Subscribes { get; private set; }
    public int Unsubscribes { get; private set; }
    public Action? OnRemove { get; set; }

    public int Count { get; set; }
    public string Label { get; set; } = "";

    public event PropertyChangedEventHandler? PropertyChanged
    {
        add { Subscribes++; _handlers += value; }
        remove
        {
            Unsubscribes++;
            _handlers -= value;
            var callback = OnRemove;
            OnRemove = null;
            callback?.Invoke();
        }
    }
}

/// <summary>
/// Simple INotifyPropertyChanged implementation for testing observable binding.
/// </summary>
public class CounterViewModel : INotifyPropertyChanged
{
    private int _count;
    private string _label = "";

    public event PropertyChangedEventHandler? PropertyChanged;

    public int Count
    {
        get => _count;
        set
        {
            _count = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
        }
    }

    public string Label
    {
        get => _label;
        set
        {
            _label = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
        }
    }
}

#endif
