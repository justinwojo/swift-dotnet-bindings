// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

using RuntimeTestsApp.Infrastructure;
using SwiftBindingsTestLib;

namespace RuntimeTestsApp.Collisions;

/// <summary>
/// Nested Swift types named like a member the binding generates on their container (<c>Payload</c>,
/// <c>Dispose</c>, a payload enum's <c>Tag</c> and <c>CaseTag</c>, a managed struct's <c>Buffer</c>
/// and <c>PayloadBuffer</c>). The container used to declare two members of one name, which failed the
/// module's compile; the nested type now takes a kind suffix and the generated member keeps its name.
/// Each test builds the renamed type, passes it through Swift and reads it back.
/// </summary>
public class GeneratedMemberTypeNameTests : TestBase
{
    public GeneratedMemberTypeNameTests(TestResults results) : base(results) { }

    public void TestPayloadEnumNestedTypesAreReachableUnderTheirSuffixedNames()
    {
        using var message = GeneratedNameMessage.Count(2);
        AssertEqual(GeneratedNameMessage.CaseTag.Count, message.Tag, "the generated Tag property still reads the case");

        using var payload = message.GetPayloadSize();
        AssertEqual(3, payload.Size, "PayloadInfo comes back from Swift");

        AssertEqual(GeneratedNameMessage.TagKind.Alpha, GeneratedNameMessage.TagMethod(true), "TagKind comes back from Swift");
        AssertEqual("beta", GeneratedNameMessage.DescribeTag(GeneratedNameMessage.TagKind.Beta), "TagKind reaches Swift");

        using var caseTag = new GeneratedNameMessage.CaseTagInfo(4);
        AssertEqual(4, caseTag.Raw, "CaseTagInfo is constructed through Swift");

        using var dispose = new GeneratedNameMessage.DisposeInfo(5);
        AssertEqual(5, dispose.Count, "DisposeInfo is constructed through Swift");
    }

    public void TestClassNestedTypesAreReachableUnderTheirSuffixedNames()
    {
        using var holder = new GeneratedNameHolder();
        using var payload = new GeneratedNameHolder.PayloadInfo(6);
        AssertEqual(12, (int)holder.Doubled(payload), "PayloadInfo reaches Swift");

        using var dispose = new GeneratedNameHolder.DisposeInfo(7);
        AssertEqual(7, dispose.Value, "DisposeInfo is constructed through Swift");
    }

    public void TestStructNestedTypesAreReachableUnderTheirSuffixedNames()
    {
        using var envelope = new GeneratedNameEnvelope("abcd");
        using var envelopePayload = new GeneratedNameEnvelope.PayloadInfo(2);
        AssertEqual(2, envelopePayload.Count, "a non-frozen struct's PayloadInfo is constructed through Swift");
        // A non-frozen struct has no Buffer member, so its nested Buffer keeps its name.
        using var envelopeBuffer = envelope.GetBuffer();
        AssertEqual(4, envelopeBuffer.Bytes, "the unrenamed nested Buffer comes back from Swift");

        using var record = new GeneratedNameRecord("r", 9);
        using var buffer = record.MakeBuffer();
        AssertEqual(9, buffer.Bytes, "a managed frozen struct's BufferInfo comes back from Swift");
        using var payloadBuffer = new GeneratedNameRecord.PayloadBufferInfo(3);
        AssertEqual(3, payloadBuffer.Items, "PayloadBufferInfo is constructed through Swift");
    }
}
