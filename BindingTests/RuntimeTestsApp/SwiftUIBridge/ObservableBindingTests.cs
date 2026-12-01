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
