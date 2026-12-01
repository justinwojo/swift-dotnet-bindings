// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftSyntax
import SwiftParser

/// Walks the syntax tree of a .swiftinterface and surfaces the inheritance-clause entries of every
/// class declaration and every extension, keyed by the dot-qualified type path
/// (`"Widget"`, `"Outer.Inner"`).
///
/// The ABI descriptor a compiled framework ships lists a class's Swift protocol conformances but
/// omits its conformances to protocols declared in Objective-C (`NSCopying`, `UIInteraction`):
/// those have no Swift conformance descriptor. The interface still spells them, so this fact is
/// the generator's only record of them. The generator decides which entries are such protocols;
/// this walker reports the clause verbatim (module selectors rendered as dots).
///
/// EXTRACTION CONTRACT:
///
/// 1. **Decl kinds**: `class` declarations record their own clause. `struct` / `enum` / `actor` /
///    `protocol` push a scope frame (so nested classes key under their parent) but record nothing.
///    `extension` records its clause under the extended type's path with the leading module
///    component stripped (first-dot), the same key shape `ObjCRuntimeNamesWalker` uses. When the
///    interface names its module, an extension of another module's type (`extension Dep.Widget`)
///    records nothing: its conformance belongs to that type, not to a local one of the same name.
///    Its scope keeps the qualified name, so a nested class under it keys under no local path.
///
/// 2. **Entry shape**: each inheritance entry's `dottedDescription` (`Foundation.NSCopying`,
///    `ObjectiveC.NSObject`), trimmed. Entries that are not a plain dotted name (`any P`,
///    compositions, generic arguments) are dropped.
///
/// 3. **Scope push gate**: identical to `ObjCRuntimeNamesWalker` (type-decl shape, word name and
///    same-line `{`).
///
/// 4. **Order**: file order; duplicates suppressed.
final class ClassInheritanceWalker: SyntaxVisitor {
    let converter: SourceLocationConverter
    /// The interface's own module (`-module-name`), or nil when the interface does not name it.
    let moduleName: String?

    private(set) var inheritedTypes: [String: [String]] = [:]

    private var scopeStack: [String] = []
    private var scopePushed: [Bool] = []

    init(converter: SourceLocationConverter, moduleName: String?) {
        self.converter = converter
        self.moduleName = moduleName
        super.init(viewMode: .sourceAccurate)
    }

    static func parse(filePath: String, source: String) -> [String: [String]] {
        let tree = Parser.parse(source: source)
        let converter = SourceLocationConverter(fileName: filePath, tree: tree)
        let walker = ClassInheritanceWalker(
            converter: converter, moduleName: ProtocolFactsWalker.extractModuleName(from: source))
        walker.walk(tree)
        return walker.inheritedTypes
    }

    override func visit(_ node: ClassDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers,
                             keyword: node.classKeyword,
                             leftBrace: node.memberBlock.leftBrace,
                             inheritance: node.inheritanceClause)
    }
    override func visitPost(_ node: ClassDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: StructDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers,
                             keyword: node.structKeyword,
                             leftBrace: node.memberBlock.leftBrace,
                             inheritance: nil)
    }
    override func visitPost(_ node: StructDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: EnumDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers,
                             keyword: node.enumKeyword,
                             leftBrace: node.memberBlock.leftBrace,
                             inheritance: nil)
    }
    override func visitPost(_ node: EnumDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ActorDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers,
                             keyword: node.actorKeyword,
                             leftBrace: node.memberBlock.leftBrace,
                             inheritance: nil)
    }
    override func visitPost(_ node: ActorDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ProtocolDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers,
                             keyword: node.protocolKeyword,
                             leftBrace: node.memberBlock.leftBrace,
                             inheritance: nil)
    }
    override func visitPost(_ node: ProtocolDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ExtensionDeclSyntax) -> SyntaxVisitorContinueKind {
        let qualified = node.extendedType.dottedDescription
        guard RegexShape.isWordOrDotOnly(qualified) else {
            scopePushed.append(false)
            return .visitChildren
        }
        let stripped: String
        var isOwnModule = true
        if let firstDot = qualified.firstIndex(of: ".") {
            if let own = moduleName {
                isOwnModule = String(qualified[..<firstDot]) == own
            }
            stripped = isOwnModule ? String(qualified[qualified.index(after: firstDot)...]) : qualified
        } else {
            stripped = qualified
        }
        // An extension's clause is recorded whatever its brace layout: a conformance-only
        // extension often prints as `extension Kit.Widget : Foundation.NSCopying {}`.
        if isOwnModule {
            record(inheritance: node.inheritanceClause, path: stripped)
        }
        guard RegexShape.opensOnSameLine(keyword: node.extensionKeyword,
                                         leftBrace: node.memberBlock.leftBrace,
                                         converter: converter) else {
            scopePushed.append(false)
            return .visitChildren
        }
        scopeStack.append(stripped)
        scopePushed.append(true)
        return .visitChildren
    }
    override func visitPost(_ node: ExtensionDeclSyntax) { leaveTypeScope() }

    private func enterTypeDecl(
        name: String,
        modifiers: DeclModifierListSyntax,
        keyword: TokenSyntax,
        leftBrace: TokenSyntax,
        inheritance: InheritanceClauseSyntax?
    ) -> SyntaxVisitorContinueKind {
        guard RegexShape.matchesTypeDeclShape(modifiers),
              RegexShape.isWordIdentifier(name),
              RegexShape.opensOnSameLine(keyword: keyword, leftBrace: leftBrace, converter: converter) else {
            scopePushed.append(false)
            return .visitChildren
        }
        scopeStack.append(name)
        scopePushed.append(true)
        record(inheritance: inheritance, path: scopeStack.joined(separator: "."))
        return .visitChildren
    }

    private func record(inheritance: InheritanceClauseSyntax?, path: String) {
        guard let inheritance else { return }
        for entry in inheritance.inheritedTypes {
            let name = entry.type.dottedDescription.trimmingCharacters(in: .whitespacesAndNewlines)
            guard !name.isEmpty, RegexShape.isWordOrDotOnly(name) else { continue }
            var list = inheritedTypes[path] ?? []
            if !list.contains(name) {
                list.append(name)
                inheritedTypes[path] = list
            }
        }
    }

    private func leaveTypeScope() {
        if let pushed = scopePushed.popLast(), pushed {
            _ = scopeStack.popLast()
        }
    }
}
