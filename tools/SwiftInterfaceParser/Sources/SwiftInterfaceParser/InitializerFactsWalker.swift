// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftSyntax
import SwiftParser

/// The initializers declared `init!`, keyed like availability: the full owner path and printed name
/// (`Widget.init(name:)`), or `bareKey|parameterSignature` when overloads share the printed name, with
/// `inout` parameters and an `async` declaration marked, since Swift overloads on both. The ABI descriptor prints an `init?` and an `init!` alike (an `Optional` result), so
/// the interface is the only record of an implicitly unwrapped one.
///
/// Overloads are staged before keys are chosen, as `ThrowsWalker` does: a normalized signature whose
/// declarations disagree (one `init?`, one `init!`) records nothing, so neither is misread.
final class InitializerFactsWalker: SyntaxVisitor {
    private(set) var implicitlyUnwrapped: [String] = []
    private var scopeStack: [String] = []
    private struct Declaration {
        let signature: String
        let isImplicitlyUnwrapped: Bool
    }
    private var declarations: [String: [Declaration]] = [:]

    init() {
        super.init(viewMode: .sourceAccurate)
    }

    static func parse(filePath _: String, source: String) -> [String] {
        let tree = Parser.parse(source: source)
        let walker = InitializerFactsWalker()
        walker.walk(tree)
        walker.finalize()
        return walker.implicitlyUnwrapped.sorted()
    }

    private func finalize() {
        for (bareKey, members) in declarations {
            let groups = Dictionary(grouping: members, by: \.signature)
            for (signature, siblings) in groups {
                guard siblings.allSatisfy(\.isImplicitlyUnwrapped) else { continue }
                implicitlyUnwrapped.append(groups.count == 1 ? bareKey : "\(bareKey)|\(signature)")
            }
        }
    }

    override func visit(_ node: ClassDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(node.name.text.replacingOccurrences(of: "`", with: "")); return .visitChildren
    }
    override func visitPost(_ node: ClassDeclSyntax) { scopeStack.removeLast() }
    override func visit(_ node: StructDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(node.name.text.replacingOccurrences(of: "`", with: "")); return .visitChildren
    }
    override func visitPost(_ node: StructDeclSyntax) { scopeStack.removeLast() }
    override func visit(_ node: EnumDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(node.name.text.replacingOccurrences(of: "`", with: "")); return .visitChildren
    }
    override func visitPost(_ node: EnumDeclSyntax) { scopeStack.removeLast() }
    override func visit(_ node: ProtocolDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(node.name.text.replacingOccurrences(of: "`", with: "")); return .visitChildren
    }
    override func visitPost(_ node: ProtocolDeclSyntax) { scopeStack.removeLast() }
    override func visit(_ node: ActorDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(node.name.text.replacingOccurrences(of: "`", with: "")); return .visitChildren
    }
    override func visitPost(_ node: ActorDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: ExtensionDeclSyntax) -> SyntaxVisitorContinueKind {
        // Same owner convention as typed throws and availability: drop the module component.
        let qualified = node.extendedType.dottedDescription.replacingOccurrences(of: "`", with: "")
        let owner = qualified.firstIndex(of: ".").map { String(qualified[qualified.index(after: $0)...]) } ?? qualified
        scopeStack.append(owner)
        return .visitChildren
    }
    override func visitPost(_ node: ExtensionDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: FunctionDeclSyntax) -> SyntaxVisitorContinueKind { .skipChildren }

    override func visit(_ node: InitializerDeclSyntax) -> SyntaxVisitorContinueKind {
        let printed = buildPrintedName(params: node.signature.parameterClause)
        let key = (scopeStack + [printed]).joined(separator: ".")
        declarations[key, default: []].append(Declaration(
            signature: AvailabilityWalker.buildAvailabilityParamSignature(
                params: node.signature.parameterClause,
                isAsync: node.signature.effectSpecifiers?.asyncSpecifier != nil),
            isImplicitlyUnwrapped: node.optionalMark?.text == "!"))
        return .skipChildren
    }

    private func buildPrintedName(params: FunctionParameterClauseSyntax) -> String {
        var labels: [String] = []
        for param in params.parameters {
            let firstName = param.firstName.text.replacingOccurrences(of: "`", with: "")
            if firstName.isEmpty { continue }
            labels.append(firstName)
        }
        if labels.isEmpty { return "init()" }
        return "init(\(labels.map { "\($0):" }.joined()))"
    }
}
