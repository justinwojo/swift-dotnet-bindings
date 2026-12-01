// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using Microsoft.Extensions.Logging;

namespace BindingsGeneration;

/// <summary>
/// Gives a struct that conforms to Foundation's <c>ContiguousBytes</c> a <c>byte[] ToArray()</c>:
/// the bytes its <c>withUnsafeBytes</c> exposes, copied out. The Swift member itself takes a
/// generic closure (<c>withUnsafeBytes&lt;R&gt;(_ body: (UnsafeRawBufferPointer) throws -&gt; R)</c>),
/// which has no C# projection, so without this a digest, an authentication code, a symmetric key
/// or a nonce offered no way to read its bytes at all.
///
/// <para>The shape follows the witness-backed Collection projection: a private Swift protocol,
/// a conformance extension on the struct that loads <c>Self</c> and calls <c>withUnsafeBytes</c>,
/// and one <c>@_cdecl</c> that opens the parent metadata C# passes in
/// (<c>SwiftObjectHelper&lt;T&gt;.GetTypeMetadata()</c>) as that protocol's metatype. That works
/// for generic structs too, with no per-parameter metadata or witness tables. The wrapper copies
/// into a caller-supplied buffer only when it is large enough and always answers the byte count,
/// so C# asks for the count, allocates, and copies in a second call.</para>
///
/// <para>Only payload-backed projections take it: the C# class holds the value behind
/// <c>_payload</c>, which is the <c>Self</c> storage the wrapper reads. The member is owned by the
/// struct's own <c>withUnsafeBytes</c> declaration (the skip row it recovers, and the unit a
/// wrapper-compile failure withdraws), and yields to any Swift member that already projects to
/// <c>ToArray</c>.</para>
/// </summary>
internal static class ContiguousBytesExportEmitter
{
    internal const string ContiguousBytesProtocol = "Foundation.ContiguousBytes";
    internal const string MemberName = "ToArray";

    /// <summary>
    /// The struct's own <c>withUnsafeBytes</c> when it conforms to <c>ContiguousBytes</c> and the
    /// projection applies, otherwise <see langword="null"/>.
    /// </summary>
    internal static MethodDecl? FindBytesAccessor(StructDecl structDecl, IReadOnlySet<string> siblingNames)
    {
        if (!structDecl.Conformances.Any(c => string.Equals(
                c.Protocol.ModuleQualifiedName, ContiguousBytesProtocol, StringComparison.Ordinal)))
            return null;

        // A Swift member that already projects to `ToArray` with no arguments keeps the name; the
        // export yields. An overload with arguments (`toArray(limit:)`) or an async one (projected
        // `ToArrayAsync`) coexists with it in C#.
        if (siblingNames.Contains(MemberName)
            || structDecl.Methods.Any(m => !m.IsConstructor
                && !m.IsAsync
                && m.CSSignature.Count == 1
                && string.Equals(NameProvider.ToPascalCase(m.Name), MemberName, StringComparison.Ordinal))
            || structDecl.Properties.Any(p => string.Equals(NameProvider.ToPascalCase(p.Name), MemberName, StringComparison.Ordinal)))
            return null;

        return structDecl.Methods.FirstOrDefault(m =>
            string.Equals(m.Name, "withUnsafeBytes", StringComparison.Ordinal)
            && m.MethodType == MethodType.Instance
            && !m.IsConstructor
            && m.CSSignature.Count == 2);
    }

    /// <summary>
    /// Emits <c>ToArray()</c> into the struct's C# class body and its Swift plumbing into the
    /// wrapper. Call inside the class body of a payload-backed struct projection.
    /// </summary>
    public static void EmitIfContiguousBytes(
        CSharpWriter csWriter,
        SwiftWriter swiftWriter,
        StructDecl structDecl,
        string typeNameWithGenerics,
        ITypeDatabase typeDatabase,
        ModuleEmissionContext? moduleCtx,
        PInvokeHelperContext? pinvokeHelperContext,
        IReadOnlySet<string> siblingNames,
        ILogger logger)
    {
        if (moduleCtx is null)
            return;
        if (FindBytesAccessor(structDecl, siblingNames) is not { } accessor)
            return;

        var owner = DeclIdFactory.ForMethod(accessor);
        using var csScope = csWriter.BeginFragment(FragmentOwners.ForDecl(accessor));
        using var swiftScope = swiftWriter.BeginFragment(FragmentOwners.ForDeclWrapper(accessor));
        // A wrapper-compile failure inside the export withdraws its owner; a later attempt must not
        // emit it again.
        if (EmissionSeam.TryDenyUpFront(accessor))
            return;

        var moduleQualifiedName = structDecl.SwiftTypeName.ModuleQualifiedName;
        var hash = EmitterUtility.DeterministicHash8($"{moduleQualifiedName}:ContiguousBytes:toArray");
        var symbol = $"SBW_Bytes_{hash}";
        var pinvokeName = $"PInvoke_bytes_{hash}";

        EmitSwiftWrapper(swiftWriter, structDecl, accessor, hash, symbol);

        var libraryPath = typeDatabase.AsyncLibraryName ?? typeDatabase.GetLibraryPath(structDecl.SwiftTypeName.Module);
        const string returnType = "nint"; // the byte count, whether or not the bytes were copied
        const string parameters = "global::System.IntPtr parentMeta, global::System.IntPtr self_, global::System.IntPtr dest, nint capacity";
        string callee;
        if (pinvokeHelperContext is not null)
        {
            // A generic struct's P/Invokes live in its non-generic helper class.
            pinvokeHelperContext.AddDeclaration(new PInvokeDeclaration
            {
                LibraryPath = libraryPath,
                EntryPoint = symbol,
                MethodName = pinvokeName,
                ReturnType = returnType,
                ParametersString = parameters,
                CallingConvention = PInvokeCallingConvention.Cdecl,
            });
            callee = $"{pinvokeHelperContext.HelperClassName}.{pinvokeName}";
        }
        else
        {
            // A non-generic struct declares its own, in the class body (C is the default convention).
            csWriter.WriteLine();
            csWriter.WriteLine($"[global::System.Runtime.InteropServices.LibraryImport(\"{libraryPath}\", EntryPoint = \"{symbol}\")]");
            csWriter.WriteLine($"private static partial {returnType} {pinvokeName}({parameters});");
            callee = pinvokeName;
        }

        EmitCSharpMember(csWriter, typeNameWithGenerics, callee);

        moduleCtx.RecordSwiftDeclarationDescription(
            ModuleEmissionContext.BuildApiManifestKey(structDecl, MemberName, "()", typeDatabase),
            $"func Foundation.ContiguousBytes.withUnsafeBytes(_:) (ContiguousBytes conformance of {moduleQualifiedName} through {SwiftDeclarationMapEmitter.Describe(accessor) ?? accessor.Name})");
        ReportCollector.RecordMemberRecovered(owner, $"{structDecl.Name}.{MemberName}()");

        logger.LogInformation(
            "Emitted ContiguousBytes export '{Member}' on '{TypeName}' via '{Symbol}'.",
            MemberName, structDecl.Name, symbol);
    }

    private static void EmitSwiftWrapper(
        SwiftWriter swiftWriter,
        StructDecl structDecl,
        MethodDecl accessor,
        string hash,
        string symbol)
    {
        var protocolName = $"_SBW_Bytes_{hash}";
        var dispatchName = $"_sbw_bytes_{hash}";
        var moduleQualifiedName = structDecl.SwiftTypeName.ModuleQualifiedName;
        // The member's own floor and every enclosing type's: the extension and the wrapper name the
        // type and call the member, so both need the stricter of the two.
        var availability = WrapperEmitterHelpers.MergeAvailability(accessor.AvailabilityAnnotations, structDecl);

        swiftWriter.WriteLine();
        swiftWriter.WriteLines($$"""
            {{OriginAnchorEmitter.LineForWrapper(accessor)}}
            private protocol {{protocolName}} {
                static func {{dispatchName}}(selfPtr: Swift.UnsafeRawPointer, dest: Swift.UnsafeMutableRawPointer?, capacity: Swift.Int) -> Swift.Int
            }
            """);

        // `Self` is the struct with any generic parameter bound by the metadata the caller passed.
        // The value is read through `any ContiguousBytes`: the call then dispatches through the
        // conformance's witness rather than whichever `withUnsafeBytes` overload ranks best on the
        // concrete type, and a conformance conditional on a generic argument is checked when it is
        // asked for (-1 when the argument does not satisfy it) instead of failing to compile. The
        // bytes are copied only when the caller's buffer holds all of them; the count is returned.
        OriginAnchorEmitter.Write(swiftWriter, FragmentOwners.ForDeclWrapper(accessor).Artifact);
        WrapperEmitterHelpers.EmitSwiftAvailability(swiftWriter, availability);
        swiftWriter.WriteLines($$"""
            extension {{moduleQualifiedName}}: {{protocolName}} {
                static func {{dispatchName}}(selfPtr: Swift.UnsafeRawPointer, dest: Swift.UnsafeMutableRawPointer?, capacity: Swift.Int) -> Swift.Int {
                    let value: Any = selfPtr.assumingMemoryBound(to: Self.self).pointee
                    guard let bytes = value as? any Foundation.ContiguousBytes else { return -1 }
                    return bytes.withUnsafeBytes { (buffer: Swift.UnsafeRawBufferPointer) -> Swift.Int in
                        if let dest = dest, let base = buffer.baseAddress, buffer.count <= capacity {
                            dest.copyMemory(from: base, byteCount: buffer.count)
                        }
                        return buffer.count
                    }
                }
            }
            """);

        swiftWriter.WriteLine();
        swiftWriter.WriteLine($"// ContiguousBytes export for {moduleQualifiedName}: copies withUnsafeBytes into dest when it fits, returns the byte count.");
        WrapperEmitterHelpers.EmitCdeclAnnotation(swiftWriter, symbol, needsMainActor: false, availabilityAnnotations: availability);
        swiftWriter.WriteLine($"public func _sbw_bytes_cdecl_{hash}(_ parentMetaPtr: Swift.UnsafeRawPointer, _ self_: Swift.UnsafeRawPointer, _ dest: Swift.UnsafeMutableRawPointer?, _ capacity: Swift.Int) -> Swift.Int {{");
        swiftWriter.Indent++;
        swiftWriter.WriteLine($"let metatype = Swift.unsafeBitCast(parentMetaPtr, to: Any.Type.self) as! any {protocolName}.Type");
        swiftWriter.WriteLine($"return metatype.{dispatchName}(selfPtr: self_, dest: dest, capacity: capacity)");
        swiftWriter.Indent--;
        swiftWriter.WriteLine("}");
    }

    private static void EmitCSharpMember(
        CSharpWriter csWriter,
        string typeNameWithGenerics,
        string callee)
    {
        csWriter.WriteLine();
        csWriter.WriteLine("/// <summary>A copy of the value's bytes — what Swift's <c>ContiguousBytes.withUnsafeBytes</c> exposes.</summary>");
        csWriter.WriteLine("public byte[] ToArray()");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine($"var __parentMeta = SwiftObjectHelper<{typeNameWithGenerics}>.GetTypeMetadata();");
        csWriter.WriteLine("var __success = false;");
        csWriter.WriteLine("_payload.DangerousAddRef(ref __success);");
        csWriter.WriteLine("try");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("var __self = _payload.DangerousGetHandle();");
        csWriter.WriteLine($"var __count = {callee}(__parentMeta.Handle, __self, IntPtr.Zero, 0);");
        // The value is a copy Swift cannot change under us, so the second call normally copies the
        // count it was given. A byte view that shrank in between was still copied (it fit) and is
        // returned trimmed; one that grew was not, so the loop asks again with the new count.
        csWriter.WriteLine("while (true)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("if (__count < 0)");
        csWriter.Indent++;
        csWriter.WriteLine($"throw new global::System.InvalidOperationException($\"{{typeof({typeNameWithGenerics})}} does not conform to Foundation.ContiguousBytes for these generic arguments.\");");
        csWriter.Indent--;
        csWriter.WriteLine("var __bytes = new byte[checked((int)__count)];");
        csWriter.WriteLine("if (__bytes.Length == 0)");
        csWriter.Indent++;
        csWriter.WriteLine("return __bytes;");
        csWriter.Indent--;
        csWriter.WriteLine("nint __copied;");
        csWriter.WriteLine("unsafe");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("fixed (byte* __dest = __bytes)");
        csWriter.Indent++;
        csWriter.WriteLine($"__copied = {callee}(__parentMeta.Handle, __self, (IntPtr)__dest, __count);");
        csWriter.Indent--;
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("if (__copied >= 0 && __copied <= __count)");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("if (__copied < __count)");
        csWriter.Indent++;
        csWriter.WriteLine("global::System.Array.Resize(ref __bytes, (int)__copied);");
        csWriter.Indent--;
        csWriter.WriteLine("return __bytes;");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("__count = __copied;");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.WriteLine("finally");
        csWriter.WriteLine("{");
        csWriter.Indent++;
        csWriter.WriteLine("if (__success)");
        csWriter.Indent++;
        csWriter.WriteLine("_payload.DangerousRelease();");
        csWriter.Indent--;
        csWriter.Indent--;
        csWriter.WriteLine("}");
        csWriter.Indent--;
        csWriter.WriteLine("}");
    }
}
