// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftSyntax
import SwiftParser

/// Walks the syntax tree of a .swiftinterface and records, for every nominal type of the module, each
/// declaration that names conformances: the type's own declaration and each extension of it, with
/// the condition the extension attaches. Keyed by the dot-qualified type path (`"Box"`,
/// `"Outer.Inner"`), the key shape `ClassInheritanceWalker` uses.
///
/// The ABI descriptor lists a generic type's conformances without their where-clauses, so
/// `extension Box: Equatable where T: Equatable` and `extension Box: Equatable {}` look alike there.
/// The generator reads this fact to tell a conformance that holds for every generic argument from
/// one that holds only for some.
///
/// EXTRACTION CONTRACT:
///
/// 1. **Decl kinds**: `struct` / `class` / `enum` / `actor` record their own inheritance clause with
///    an empty condition (a type's own clause is unconditional). `protocol` pushes a scope frame and
///    records nothing (a protocol's clause is refinement, not conformance). `extension` records its
///    clause under the extended type's path with the leading module component stripped, as
///    `ClassInheritanceWalker` does, and records nothing for an extension of another module's type
///    when the interface names its module.
///
/// 2. **Condition**: the extension's generic arguments on the extended type (`Box<Int>`), then its
///    `where` clause, whitespace-collapsed and joined by a space; "" when it has neither. Any
///    non-empty condition makes the declaration's conformances conditional.
///
/// 3. **Entry shape**: each inheritance entry's `dottedDescription`, trimmed. A composition
///    (`Tagged & Other`) records each of its members, and an attributed entry (`@unchecked Sendable`,
///    `@retroactive Kit.P`) records its base type. A suppression (`~Copyable`) names no conformance
///    and records nothing. Any other shape (a generic superclass, `Kit.Base<T>`) is dropped from an
///    unconditional clause; under a condition it records its whitespace-collapsed text, which names
///    no type the generator can resolve, so a reader treats that condition as unread rather than
///    absent. A declaration whose clause keeps no entry records nothing.
///
/// 4. **Type aliases**: an entry naming one of the interface's own type aliases records the alias's
///    target instead (`typealias Persistable = Swift.Codable` makes `Kit.Persistable` record
///    `Swift.Codable`; an alias of a composition records each member), through the same alias index
///    that desugars signatures (`ClosureTypeAliasIndex`). Swift resolves the alias to that target, and
///    the generator's type databases hold no record of a module-level alias, so the alias name would
///    otherwise read as a type it cannot resolve.
///
/// 5. **Scope push gate**: identical to `ClassInheritanceWalker`.
///
/// 6. **Order**: file order. Every declaration is its own record, so a type with an unconditional
///    and a conditional extension carries both.
final class ConformanceClauseWalker: SyntaxVisitor {
    let converter: SourceLocationConverter
    /// The interface's own module (`-module-name`), or nil when the interface does not name it.
    let moduleName: String?
    /// The interface's type aliases, which an entry may name (contract item 4).
    let aliases: ClosureTypeAliasIndex

    private(set) var clauses: [String: [ConformanceClauseJson]] = [:]

    private var scopeStack: [String] = []
    private var scopePushed: [Bool] = []

    init(converter: SourceLocationConverter, moduleName: String?, aliases: ClosureTypeAliasIndex) {
        self.converter = converter
        self.moduleName = moduleName
        self.aliases = aliases
        super.init(viewMode: .sourceAccurate)
    }

    static func parse(filePath: String, source: String) -> [String: [ConformanceClauseJson]] {
        let tree = Parser.parse(source: source)
        let converter = SourceLocationConverter(fileName: filePath, tree: tree)
        let walker = ConformanceClauseWalker(
            converter: converter, moduleName: ProtocolFactsWalker.extractModuleName(from: source),
            aliases: ClosureTypeAliasIndex.build(tree))
        walker.walk(tree)
        return walker.clauses
    }

    override func visit(_ node: ClassDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers, keyword: node.classKeyword,
                             leftBrace: node.memberBlock.leftBrace, inheritance: node.inheritanceClause)
    }
    override func visitPost(_ node: ClassDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: StructDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers, keyword: node.structKeyword,
                             leftBrace: node.memberBlock.leftBrace, inheritance: node.inheritanceClause)
    }
    override func visitPost(_ node: StructDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: EnumDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers, keyword: node.enumKeyword,
                             leftBrace: node.memberBlock.leftBrace, inheritance: node.inheritanceClause)
    }
    override func visitPost(_ node: EnumDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ActorDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers, keyword: node.actorKeyword,
                             leftBrace: node.memberBlock.leftBrace, inheritance: node.inheritanceClause)
    }
    override func visitPost(_ node: ActorDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ProtocolDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, modifiers: node.modifiers, keyword: node.protocolKeyword,
                             leftBrace: node.memberBlock.leftBrace, inheritance: nil)
    }
    override func visitPost(_ node: ProtocolDeclSyntax) { leaveTypeScope() }

    override func visit(_ node: ExtensionDeclSyntax) -> SyntaxVisitorContinueKind {
        // The extended type without generic arguments (`Kit.Box` for `Kit.Box<Swift.Int>`); the
        // arguments are part of the condition.
        let extended = node.extendedType
        let baseType: TypeSyntax
        var headerArguments = ""
        if let identifier = extended.as(IdentifierTypeSyntax.self), let arguments = identifier.genericArgumentClause {
            baseType = TypeSyntax(identifier.with(\.genericArgumentClause, nil))
            headerArguments = collapseWhitespace(arguments.trimmedDescription)
        } else if let member = extended.as(MemberTypeSyntax.self), let arguments = member.genericArgumentClause {
            baseType = TypeSyntax(member.with(\.genericArgumentClause, nil))
            headerArguments = collapseWhitespace(arguments.trimmedDescription)
        } else {
            baseType = extended
        }
        let qualified = baseType.dottedDescription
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
        if isOwnModule {
            let whereText = node.genericWhereClause.map { collapseWhitespace($0.trimmedDescription) } ?? ""
            let condition = [headerArguments, whereText].filter { !$0.isEmpty }.joined(separator: " ")
            record(inheritance: node.inheritanceClause, path: stripped, condition: condition)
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
        record(inheritance: inheritance, path: scopeStack.joined(separator: "."), condition: "")
        return .visitChildren
    }

    private func record(inheritance: InheritanceClauseSyntax?, path: String, condition: String) {
        guard let inheritance else { return }
        var names: [String] = []
        for entry in inheritance.inheritedTypes {
            appendEntries(of: entry.type, keepingUnread: !condition.isEmpty, to: &names)
        }
        guard !names.isEmpty else { return }
        clauses[path, default: []].append(ConformanceClauseJson(inheritedTypes: names, condition: condition))
    }

    /// Appends the names one inheritance entry conforms the type to (contract item 3).
    private func appendEntries(of type: TypeSyntax, keepingUnread: Bool, to names: inout [String], aliasDepth: Int = 0) {
        if let composition = type.as(CompositionTypeSyntax.self) {
            for element in composition.elements {
                appendEntries(of: element.type, keepingUnread: keepingUnread, to: &names, aliasDepth: aliasDepth)
            }
            return
        }
        if let attributed = type.as(AttributedTypeSyntax.self) {
            appendEntries(of: attributed.baseType, keepingUnread: keepingUnread, to: &names, aliasDepth: aliasDepth)
            return
        }
        if type.is(SuppressedTypeSyntax.self) {
            return
        }
        // The bound only guards a self-referential alias, which the index leaves partly expanded.
        if aliasDepth < 4, let target = aliases.desugared(type, moduleName: moduleName) {
            // The index rewrites a whole-entry alias in place; a target it had to parenthesize is the
            // same type.
            var unwrapped = target
            while let tuple = unwrapped.as(TupleTypeSyntax.self), tuple.elements.count == 1,
                  let only = tuple.elements.first, only.firstName == nil {
                unwrapped = only.type
            }
            appendEntries(of: unwrapped, keepingUnread: keepingUnread, to: &names, aliasDepth: aliasDepth + 1)
            return
        }
        let dotted = type.dottedDescription.trimmingCharacters(in: .whitespacesAndNewlines)
        let name: String
        if RegexShape.isWordOrDotOnly(dotted) {
            name = dotted
        } else if keepingUnread {
            name = collapseWhitespace(dotted)
        } else {
            return
        }
        guard !name.isEmpty, !names.contains(name) else { return }
        names.append(name)
    }

    private func leaveTypeScope() {
        if let pushed = scopePushed.popLast(), pushed {
            _ = scopeStack.popLast()
        }
    }

    private func collapseWhitespace(_ text: String) -> String {
        text.split(whereSeparator: { $0.isWhitespace }).joined(separator: " ")
    }
}
