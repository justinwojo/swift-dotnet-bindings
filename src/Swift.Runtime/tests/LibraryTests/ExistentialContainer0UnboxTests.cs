// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Swift.Runtime;
using Xunit;

namespace BindingsGeneration.Tests;

/// <summary>
/// An <c>Any</c> C# cannot read is refused with <see cref="NotSupportedException"/> naming what it
/// held, including a container that holds no type metadata at all.
/// </summary>
public class ExistentialContainer0UnboxTests
{
    [Fact]
    public void Unbox_ContainerWithoutMetadata_RefusesWithTheDocumentedException()
    {
        var ex = Assert.Throws<NotSupportedException>(() => ExistentialContainer0.Unbox(default));
        Assert.Contains("<no type metadata>", ex.Message);
    }
}
