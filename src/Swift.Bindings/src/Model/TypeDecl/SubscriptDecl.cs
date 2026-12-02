// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

namespace BindingsGeneration;

/// <summary>
/// Represents a subscript declaration.
/// Subscripts enable access using bracket syntax like array[index] or dictionary[key].
/// </summary>
public record SubscriptDecl : BaseDecl
{
    /// <summary>
    /// The return type of the subscript (the element type).
    /// </summary>
    public required TypeSpec ReturnTypeSpec { get; set; }

    /// <summary>
    /// The index parameters for the subscript.
    /// Swift supports multiple indices: subscript(row: Int, col: Int) -> T
    /// </summary>
    public required IReadOnlyList<ArgumentDecl> IndexParameters { get; init; }

    /// <summary>
    /// Indicates if the subscript is static.
    /// </summary>
    public required bool IsStatic { get; set; }

    /// <summary>
    /// The accessors available for this subscript (Get, Set, or both).
    /// </summary>
    public required IReadOnlyList<AccessorDecl> Accessors { get; init; }

    /// <summary>
    /// The subscript's name with its argument labels as the ABI prints them (<c>subscript(_:)</c>),
    /// or null when the parser had none.
    /// </summary>
    public string? PrintedName { get; init; }

    /// <summary>
    /// The mangled name of the subscript declaration.
    /// </summary>
    public required string MangledName { get; set; }

    /// <summary>
    /// Whether this subscript is <c>@usableFromInline internal</c> (or otherwise not part
    /// of the module's public surface). Classified from the ABI JSON the same way methods
    /// and properties are: such a subscript would emit a C# indexer whose Swift-side
    /// <c>@_cdecl</c> wrapper references a symbol the module doesn't export, so it must be
    /// suppressed. See <c>MethodDecl.IsModuleInternal</c> / <c>PropertyDecl.IsModuleInternal</c>.
    /// </summary>
    public bool IsModuleInternal { get; set; } = false;

    /// <summary>
    /// Whether this subscript is <c>@_spi</c>-protected (visible only to SPI consumers).
    /// Suppressed from bindings, mirroring the method/property paths.
    /// </summary>
    public bool IsSpiProtected { get; set; } = false;

    /// <summary>
    /// Whether the ABI marks this subscript as a protocol requirement. Mirrors
    /// <see cref="PropertyDecl.IsProtocolRequirement"/>.
    /// </summary>
    public bool IsProtocolRequirement { get; set; } = false;

    /// <summary>
    /// Whether this subscript was declared in an extension. On a protocol, an extension subscript
    /// that is not a requirement is a default every conformer inherits, not part of the contract.
    /// Mirrors <see cref="PropertyDecl.IsFromExtension"/>.
    /// </summary>
    public bool IsFromExtension { get; set; } = false;

    /// <summary>
    /// Whether the subscript is declared <c>final</c> (the ABI descriptor's <c>Final</c> attribute).
    /// </summary>
    public bool IsFinal { get; set; } = false;

    /// <summary>
    /// Whether the subscript is <c>open</c> as Swift sees it (the ABI descriptor's <c>isOpen</c>).
    /// Read <see cref="IsSwiftOverridable"/> rather than this alone.
    /// </summary>
    public bool IsOpen { get; set; } = false;

    /// <summary>
    /// Whether code outside the defining module may override this subscript in Swift
    /// (<see cref="SwiftOverridability.IsSwiftOverridable(SubscriptDecl)"/>).
    /// </summary>
    public bool IsSwiftOverridable => SwiftOverridability.IsSwiftOverridable(this);

    /// <summary>
    /// Whether this subscript has a getter.
    /// </summary>
    public bool HasGetter => Accessors.Any(a => a is GetAccessorDecl);

    /// <summary>
    /// Whether this subscript has a setter.
    /// </summary>
    public bool HasSetter => Accessors.Any(a => a is SetAccessorDecl);
}
