// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftSyntax
import SwiftParser

/// The classes and class members the interface declares `open`: the only declarations code outside
/// the module may subclass or override. The ABI descriptor's `isOpen` key is not a reliable record of
/// that. A descriptor produced from some builds marks plain `public` members of an open class (and
/// `override public` ones) `isOpen: true`, and an override bridge that trusts it overrides a member
/// swiftc then refuses ("overriding non-open property outside of its defining module").
///
/// Keys, with the module component dropped from every owner path:
/// - a class: its type path (`Outer.Inner`);
/// - a method: `Owner.name(labels:)`, with a `static ` prefix for a `class`/`static` member, keyed
///   like availability (`bareKey|signature`, `inout` and `async` marked) when the overloads of one
///   printed name disagree;
/// - a property: `Owner.name` (`static ` prefixed likewise);
/// - a subscript: `Owner.subscript(labels:)` (`static ` prefixed likewise), only when every
///   subscript of that printed name is open.
///
/// Only members declared in a class body are recorded: a member of an extension is statically
/// dispatched (an `@objc` one aside), so it has no slot an outside subclass could override. A key
/// whose declarations disagree under one signature is left out, so the consumer reads it as not open.
final class OpenDeclarationsWalker: SyntaxVisitor {
    private(set) var openDeclarations: [String] = []

    private struct Scope {
        let name: String
        let isClass: Bool
    }
    private var scopeStack: [Scope] = []

    private struct Declaration {
        let signature: String
        let isOpen: Bool
    }
    private var functions: [String: [Declaration]] = [:]
    private var subscripts: [String: [Bool]] = [:]

    init() {
        super.init(viewMode: .sourceAccurate)
    }

    static func parse(filePath _: String, source: String) -> [String] {
        let tree = Parser.parse(source: source)
        let walker = OpenDeclarationsWalker()
        walker.walk(tree)
        walker.finalize()
        return walker.openDeclarations.sorted()
    }

    private func finalize() {
        for (bareKey, declarations) in functions {
            if declarations.allSatisfy(\.isOpen) {
                openDeclarations.append(bareKey)
                continue
            }
            let groups = Dictionary(grouping: declarations, by: \.signature)
            for (signature, siblings) in groups where siblings.allSatisfy(\.isOpen) {
                openDeclarations.append("\(bareKey)|\(signature)")
            }
        }
        for (key, opens) in subscripts where opens.allSatisfy({ $0 }) {
            openDeclarations.append(key)
        }
    }

    private var ownerPath: String { scopeStack.map(\.name).joined(separator: ".") }

    /// True when the innermost scope is a class body (not an extension, struct, enum or protocol).
    private var isInClassBody: Bool { scopeStack.last?.isClass == true }

    private static func isOpen(_ modifiers: DeclModifierListSyntax) -> Bool {
        DeclAccess.hasAccess(modifiers, ["open"])
    }

    private static func isTypeMember(_ modifiers: DeclModifierListSyntax) -> Bool {
        modifiers.contains { ($0.name.text == "static" || $0.name.text == "class") && $0.detail == nil }
    }

    private func memberKey(_ printedName: String, modifiers: DeclModifierListSyntax) -> String {
        let key = "\(ownerPath).\(printedName)"
        return Self.isTypeMember(modifiers) ? "static \(key)" : key
    }

    // MARK: - Scopes

    override func visit(_ node: ClassDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(Scope(name: DeclAccess.unescape(node.name.text), isClass: true))
        if Self.isOpen(node.modifiers) {
            openDeclarations.append(ownerPath)
        }
        return .visitChildren
    }
    override func visitPost(_ node: ClassDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: StructDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(Scope(name: DeclAccess.unescape(node.name.text), isClass: false)); return .visitChildren
    }
    override func visitPost(_ node: StructDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: EnumDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(Scope(name: DeclAccess.unescape(node.name.text), isClass: false)); return .visitChildren
    }
    override func visitPost(_ node: EnumDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: ProtocolDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(Scope(name: DeclAccess.unescape(node.name.text), isClass: false)); return .visitChildren
    }
    override func visitPost(_ node: ProtocolDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: ActorDeclSyntax) -> SyntaxVisitorContinueKind {
        scopeStack.append(Scope(name: DeclAccess.unescape(node.name.text), isClass: false)); return .visitChildren
    }
    override func visitPost(_ node: ActorDeclSyntax) { scopeStack.removeLast() }

    override func visit(_ node: ExtensionDeclSyntax) -> SyntaxVisitorContinueKind {
        // Same owner convention as availability: drop the module component. A class nested in an
        // extension (`extension Outer { open class Inner }`) is still recorded under its full path.
        let qualified = node.extendedType.dottedDescription.replacingOccurrences(of: "`", with: "")
        let owner = qualified.firstIndex(of: ".").map { String(qualified[qualified.index(after: $0)...]) } ?? qualified
        scopeStack.append(Scope(name: owner, isClass: false))
        return .visitChildren
    }
    override func visitPost(_ node: ExtensionDeclSyntax) { scopeStack.removeLast() }

    // MARK: - Members

    override func visit(_ node: FunctionDeclSyntax) -> SyntaxVisitorContinueKind {
        guard isInClassBody, let name = DeclAccess.memberName(node.name) else { return .skipChildren }
        let params = node.signature.parameterClause
        let labels = params.parameters.map { DeclAccess.unescape($0.firstName.text) + ":" }.joined()
        let key = memberKey("\(name)(\(labels))", modifiers: node.modifiers)
        functions[key, default: []].append(Declaration(
            signature: AvailabilityWalker.buildAvailabilityParamSignature(
                params: params,
                isAsync: node.signature.effectSpecifiers?.asyncSpecifier != nil),
            isOpen: Self.isOpen(node.modifiers)))
        return .skipChildren
    }

    override func visit(_ node: VariableDeclSyntax) -> SyntaxVisitorContinueKind {
        guard isInClassBody, Self.isOpen(node.modifiers) else { return .skipChildren }
        for binding in node.bindings {
            guard let pattern = binding.pattern.as(IdentifierPatternSyntax.self) else { continue }
            openDeclarations.append(memberKey(DeclAccess.unescape(pattern.identifier.text), modifiers: node.modifiers))
        }
        return .skipChildren
    }

    override func visit(_ node: SubscriptDeclSyntax) -> SyntaxVisitorContinueKind {
        guard isInClassBody else { return .skipChildren }
        let key = memberKey(AvailabilityWalker.buildPrintedNameForSubscript(params: node.parameterClause),
                            modifiers: node.modifiers)
        subscripts[key, default: []].append(Self.isOpen(node.modifiers))
        return .skipChildren
    }

    override func visit(_ node: InitializerDeclSyntax) -> SyntaxVisitorContinueKind { .skipChildren }
}
