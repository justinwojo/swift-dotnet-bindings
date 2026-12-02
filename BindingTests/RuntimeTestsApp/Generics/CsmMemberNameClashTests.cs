// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Generics;

/// <summary>
/// A generic method spelled like a property or nested type of its own parent binds its concrete
/// specializations under the name the open-generic overload already uses, so the parent's member
/// keeps its name and the type still compiles. The Swift side folds the conformer's tag into each
/// result, so a call that reaches the wrong pairing fails.
/// </summary>
public class CsmMemberNameClashTests : TestBase
{
    public CsmMemberNameClashTests(TestResults results) : base(results) { }

    public void TestSpecializationBesideAPropertyOfItsNameReachesItsConformer()
    {
        using var board = new CsmNameClashBoard();
        AssertEqual(7, board.Render, "the property keeps its own name");

        using var plain = new CsmNameClashPlain();
        using var bold = new CsmNameClashBold();
        AssertEqual(17, board.RenderMethod(plain), "the plain style reaches render(_:)");
        AssertEqual(27, board.RenderMethod(bold), "the bold style reaches render(_:)");
    }

    public void TestSpecializationBesideANestedTypeOfItsNameReachesItsConformer()
    {
        using var board = new CsmNameClashBoard();
        using var plain = new CsmNameClashPlain();
        using var bold = new CsmNameClashBold();
        AssertEqual(104, board.LayoutMethod(plain, 4), "the plain style reaches layout(_:columns:)");
        AssertEqual(204, board.LayoutMethod(bold, 4), "the bold style reaches layout(_:columns:)");

        using var layout = new CsmNameClashBoard.Layout();
        AssertEqual(3, layout.Columns, "the nested type keeps its own name");
    }
}
