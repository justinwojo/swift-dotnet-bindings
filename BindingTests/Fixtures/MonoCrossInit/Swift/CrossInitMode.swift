// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

// The binding whose enum another assembly uses only as a type argument (nuke binding-tests
// --mono-crossinit). A payload-free, non-frozen enum binds as a plain C# enum whose Swift metadata,
// case codec and Hashable conformance symbol are registered by the binding's module initializer and
// nothing else, so a module that never calls into this binding never runs that initializer itself.
public enum CrossInitMode {
    case first
    case second
    case third
}
