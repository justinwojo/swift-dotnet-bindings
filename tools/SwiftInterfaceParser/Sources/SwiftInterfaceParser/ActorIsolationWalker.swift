// Copyright (c) 2026 Justin Wojciechowski.
// Licensed under the MIT License.

import Foundation
import SwiftSyntax
import SwiftParser

/// Walks the syntax tree of a .swiftinterface and surfaces the actor-isolation cluster:
/// `customActorTypes`, `customActorIsolatorMap`, `actorIsolatedMembers`,
/// `mainActorIsolatedMembers`, and `nonisolatedMembers`.
///
/// The five facts share a single tree pass because their inputs are intertwined —
/// `customActorTypes` feeds the short-name set used for member-level custom-actor
/// matching, and `mainActorIsolatedMembers` is a strict subset of
/// `actorIsolatedMembers` keyed off the same per-decl attribute scan.
///
/// EXTRACTION CONTRACT:
///
/// 1. **Member key shape (`actorIsolatedMembers`, `mainActorIsolatedMembers`,
///    `nonisolatedMembers`)**: full dot-joined nested type path + `.` + printedName,
///    prefixed `static ` for a `static`/`class` member (never for an initializer).
///    For free functions: bare `printedName` only (no type prefix). Extension
///    declarations push the FIRST-DOT-STRIPPED qualified type path.
///
///    Isolation is a fact about one declaration, and overloads share a printedName. Every
///    declaration (annotated or not) is staged under its key with its normalized parameter
///    signature (`AvailabilityWalker.buildParamSignature`, the one the throws and signature
///    facts use; empty for a property), and each fact set is written per family:
///      - every declaration has the fact → the bare key;
///      - none has it → nothing;
///      - they disagree → the family marker `key|*`, then `key|<sig>` for a signature whose
///        declarations all have the fact and `key|!<sig>` for one whose declarations all lack
///        it. A signature whose declarations disagree gets neither; its declarations are then
///        told apart by their qualified signature (`AvailabilityWalker.buildQualifiedParamSignature`,
///        which keeps `inout`, the type qualifiers, optionality and `async`): `key|=<qsig>` for
///        one whose declarations all have the fact, `key|!=<qsig>` for one whose declarations
///        all lack it. A declaration neither places takes the set's conservative default.
///
///    Subscripts key as `[static ]Type.subscript(<labels>)`, the ABI's printedName for them.
///
/// 2. **Custom-actor short-name set**: built from `customActorTypes` qualified paths
///    by taking each path's last `.`-separated component. Used for:
///      a) The local-actor pattern `@(?:\w+\.)?(<name>|...)\b` when building
///         `customActorIsolatorMap`.
///      b) The custom-actor pattern `@(?:\w+\.)?(?:<name>|...)\b` when detecting
///         actor-isolated members.
///    Both patterns demand the same name set and treat module-prefix optionally.
///
/// 3. **Imported custom-actor heuristic** (`@(?:\w+\.)+(?!MainActor\b)(\w*Actor)\b`):
///    BOTH `customActorIsolatorMap` (type level) and `actorIsolatedMembers` (member level)
///    use this fallback after the local short-name set fails. This is a DELIBERATE
///    extension: earlier, member-level detection consulted only `customActorTypeNames`
///    and so missed a member isolated to a global actor imported from another module.
///    Member-level detection now includes the imported fallback — a deliberate, bounded
///    extension. A member isolated to an imported custom global actor is async from
///    outside that domain just like a same-file one, so the walker surfaces it correctly.
///
/// 4. **Suppressions**:
///    - `actor` keyword decls are NOT eligible for member-level isolation processing
///      (the `customActorRegex`/`MainActorAnnotationRegex` shape still hits them, but
///      the type's own decl is filtered by `ActorDeclRegex` checks). For
///      `customActorIsolatorMap`, we skip when the decl line itself matches `actor`
///      because `@MyActor public actor MyActor` is the actor-keyword form — already
///      tracked by `customActorTypes`.
///    - `MainActorIsolatedMembers` is a strict subset of `actorIsolatedMembers` —
///      a member is in BOTH iff its triggering attribute is `@MainActor` /
///      `@_Concurrency.MainActor`. Custom-actor-only isolation goes to
///      `actorIsolatedMembers` only.
///
/// 5. **Free-function path**: `public`/`open` `func` and `var`/`let` at top level, keyed by
///    the bare printedName (a function) or name (a variable). A `nonisolated` free function
///    enters `nonisolatedMembers` like a member does.
///
/// 6. **Custom-actor decl-level skip**: `customActorIsolatorMap` records only when
///    the type decl is NOT an `actor` keyword decl — `@MyActor public actor MyActor`
///    doesn't get a self-entry.
///
/// 7. **CustomActorIsolatorMap "first match wins"**: repeated annotations on the same
///    qualified path don't overwrite. We emit only the first match.
///
/// 8. **Top-level free function with @MainActor**: bare `printedName` key (no type
///    prefix).
final class ActorIsolationWalker: SyntaxVisitor {
    let filePath: String
    let converter: SourceLocationConverter

    /// Output buckets — sorted to dedupe / stabilize JSON output before being
    /// converted into Sets / Dicts.
    private var actorIsolatedMembers: Set<String> = []
    private var mainActorIsolatedMembers: Set<String> = []
    private var nonisolatedMembers: Set<String> = []

    /// One declaration's isolation, staged under its member key until the walk ends, when each
    /// family is written out (`writeFamilies`).
    private struct StagedIsolation {
        let signature: String
        let qualifiedSignature: String
        let isActorIsolated: Bool
        let isMainActorIsolated: Bool
        let isNonisolated: Bool
    }
    private var stagedMembers: [String: [StagedIsolation]] = [:]
    private(set) var customActorTypes: [String] = []
    private(set) var customActorIsolatorMap: [String: String] = [:]

    /// Set of "leaf" custom-actor names (e.g., "MyServiceActor"). Built lazily
    /// after the first walk pass collects `customActorTypes`. Empty during the
    /// initial pass — the cluster does both passes inline so `actorIsolatedMembers`
    /// can match against custom-actor names declared anywhere in the same file.
    private var customActorShortNames: Set<String> = []

    /// Scope stack: name + isExtension flag. For nested types we push the simple
    /// name; for extensions we push the qualified type path with the first dot
    /// component (module prefix) stripped.
    private struct Scope {
        let name: String
        let isExtension: Bool
    }
    private var scopeStack: [Scope] = []

    /// Parallel stack: each visited type/extension records whether it actually
    /// pushed a frame on `scopeStack`. The gated-push pattern ensures `visitPost`
    /// only pops when the corresponding `visit` actually pushed.
    private var scopePushed: [Bool] = []

    init(filePath: String, source: String, customActorShortNames: Set<String> = []) {
        self.filePath = filePath
        self.converter = SourceLocationConverter(fileName: filePath, tree: Parser.parse(source: source))
        self.customActorShortNames = customActorShortNames
        super.init(viewMode: .sourceAccurate)
    }

    /// Two-pass entry. Pass 1 walks the tree to collect `customActorTypes`. Pass 2
    /// re-walks with the resulting short-name set so member-level custom-actor
    /// detection can match against actor names declared anywhere in the same file.
    static func parse(filePath: String, source: String) -> ActorIsolationResult {
        let tree = Parser.parse(source: source)

        // Pass 1: discover custom actor types only.
        let pass1 = ActorIsolationWalker(filePath: filePath, source: source)
        pass1.collectCustomActorTypesOnly = true
        pass1.walk(tree)

        // Build short-name set: strip everything before the last `.`, drop empty leftovers, dedupe.
        var shortNames = Set<String>()
        for qualified in pass1.customActorTypes {
            let leaf: String
            if let dotIdx = qualified.lastIndex(of: ".") {
                leaf = String(qualified[qualified.index(after: dotIdx)...])
            } else {
                leaf = qualified
            }
            if !leaf.isEmpty {
                shortNames.insert(leaf)
            }
        }

        // Pass 2: full extraction with the short-name set in hand.
        let pass2 = ActorIsolationWalker(filePath: filePath, source: source, customActorShortNames: shortNames)
        pass2.walk(tree)
        pass2.writeFamilies()

        return ActorIsolationResult(
            actorIsolatedMembers: Array(pass2.actorIsolatedMembers).sorted(),
            mainActorIsolatedMembers: Array(pass2.mainActorIsolatedMembers).sorted(),
            nonisolatedMembers: Array(pass2.nonisolatedMembers).sorted(),
            customActorTypes: pass2.customActorTypes,
            customActorIsolatorMap: pass2.customActorIsolatorMap
        )
    }

    /// Pass-1 mode: skip member-level work. Set by `parse(...)` between the two walks.
    private var collectCustomActorTypesOnly: Bool = false

    // MARK: - Type declarations

    override func visit(_ node: ClassDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, isActor: false,
                             attributes: node.attributes, modifiers: node.modifiers,
                             keyword: node.classKeyword,
                             leftBrace: node.memberBlock.leftBrace)
    }
    override func visitPost(_ node: ClassDeclSyntax) { exitTypeDecl() }

    override func visit(_ node: StructDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, isActor: false,
                             attributes: node.attributes, modifiers: node.modifiers,
                             keyword: node.structKeyword,
                             leftBrace: node.memberBlock.leftBrace)
    }
    override func visitPost(_ node: StructDeclSyntax) { exitTypeDecl() }

    override func visit(_ node: EnumDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, isActor: false,
                             attributes: node.attributes, modifiers: node.modifiers,
                             keyword: node.enumKeyword,
                             leftBrace: node.memberBlock.leftBrace)
    }
    override func visitPost(_ node: EnumDeclSyntax) { exitTypeDecl() }

    override func visit(_ node: ProtocolDeclSyntax) -> SyntaxVisitorContinueKind {
        return enterTypeDecl(name: node.name.text, isActor: false,
                             attributes: node.attributes, modifiers: node.modifiers,
                             keyword: node.protocolKeyword,
                             leftBrace: node.memberBlock.leftBrace)
    }
    override func visitPost(_ node: ProtocolDeclSyntax) { exitTypeDecl() }

    /// `actor X { }` declarations — eligible for `customActorTypes` only when the
    /// access modifier is `public` or `open` (the `ActorDeclRegex` shape:
    /// `(?:public|open)\s+actor\s+(\w+)`). Scope push gated through the same
    /// TypeDeclRegex shape as other types so non-matching shapes (e.g., bodies
    /// that open on a later line, backtick-escaped names) don't push.
    override func visit(_ node: ActorDeclSyntax) -> SyntaxVisitorContinueKind {
        let pushed = pushTypeScopeIfMatching(name: node.name.text,
                                             modifiers: node.modifiers,
                                             keyword: node.actorKeyword,
                                             leftBrace: node.memberBlock.leftBrace,
                                             isExtension: false)
        if pushed,
           let access = firstAccessModifier(node.modifiers),
           access == "public" || access == "open" {
            let qualifiedPath = scopeStack.map { $0.name }.joined(separator: ".")
            // Pass-1 collects this; pass-2 re-emits it deterministically.
            if !customActorTypes.contains(qualifiedPath) {
                customActorTypes.append(qualifiedPath)
            }
        }
        // CustomActorIsolatorMap skips actor-keyword decls (the `ActorDeclRegex` shape).
        // The actor-keyword form is tracked by `customActorTypes`, not here.
        return .visitChildren
    }
    override func visitPost(_ node: ActorDeclSyntax) { exitTypeDecl() }

    /// Extensions push scope with first-dot-stripped qualified type path.
    /// Push gated on same-line `{` AND a `[\w.]+` extended-type capture.
    override func visit(_ node: ExtensionDeclSyntax) -> SyntaxVisitorContinueKind {
        guard RegexShape.opensOnSameLine(keyword: node.extensionKeyword,
                                         leftBrace: node.memberBlock.leftBrace,
                                         converter: converter) else {
            scopePushed.append(false)
            return .visitChildren
        }
        let qualified = node.extendedType.dottedDescription
        guard RegexShape.isWordOrDotOnly(qualified) else {
            scopePushed.append(false)
            return .visitChildren
        }
        let stripped: String
        if let firstDot = qualified.firstIndex(of: ".") {
            stripped = String(qualified[qualified.index(after: firstDot)...])
        } else {
            stripped = qualified
        }
        scopeStack.append(Scope(name: stripped, isExtension: true))
        scopePushed.append(true)
        return .visitChildren
    }
    override func visitPost(_ node: ExtensionDeclSyntax) { exitTypeDecl() }

    // MARK: - Member declarations

    override func visit(_ node: FunctionDeclSyntax) -> SyntaxVisitorContinueKind {
        if collectCustomActorTypesOnly { return .skipChildren }
        // A keyword-named member keys by its unescaped name, as the ABI prints it.
        let kind = MemberKind.function(name: DeclAccess.unescape(node.name.text))
        emitMember(kind: kind, attributes: node.attributes, modifiers: node.modifiers, params: node.signature.parameterClause,
                   isAsync: node.signature.effectSpecifiers?.asyncSpecifier != nil)
        return .skipChildren
    }

    override func visit(_ node: InitializerDeclSyntax) -> SyntaxVisitorContinueKind {
        if collectCustomActorTypesOnly { return .skipChildren }
        let kind = MemberKind.initializer
        emitMember(kind: kind, attributes: node.attributes, modifiers: node.modifiers, params: node.signature.parameterClause,
                   isAsync: node.signature.effectSpecifiers?.asyncSpecifier != nil)
        return .skipChildren
    }

    /// A subscript is isolated like a property: a global-actor-isolated type prints the
    /// attribute on it, and an actor's instance subscript is isolated to the instance.
    override func visit(_ node: SubscriptDeclSyntax) -> SyntaxVisitorContinueKind {
        if collectCustomActorTypesOnly { return .skipChildren }
        emitMember(kind: .subscript, attributes: node.attributes, modifiers: node.modifiers, params: node.parameterClause,
                   isAsync: false)
        return .skipChildren
    }

    override func visit(_ node: VariableDeclSyntax) -> SyntaxVisitorContinueKind {
        if collectCustomActorTypesOnly { return .skipChildren }
        // VariableDecl can declare multiple bindings (`var x, y, z`); only the FIRST
        // identifier (the `(?:var|let)\s+(\w+)` word-identifier capture) is keyed.
        guard let firstBinding = node.bindings.first,
              let identifier = firstBinding.pattern.as(IdentifierPatternSyntax.self) else {
            return .skipChildren
        }
        let kind = MemberKind.property(name: DeclAccess.unescape(identifier.identifier.text))
        emitMember(kind: kind, attributes: node.attributes, modifiers: node.modifiers, params: nil, isAsync: false)
        return .skipChildren
    }

    // MARK: - Helpers

    /// Used by `enterTypeDecl` for class/struct/enum/protocol — and by the actor
    /// branch directly. Pushes scope through the gated type-decl shape predicate.
    /// Then, if the decl is a non-actor type with a custom-actor attribute,
    /// contributes to `customActorIsolatorMap`.
    private func enterTypeDecl(name: String, isActor: Bool,
                               attributes: AttributeListSyntax,
                               modifiers: DeclModifierListSyntax,
                               keyword: TokenSyntax,
                               leftBrace: TokenSyntax) -> SyntaxVisitorContinueKind {
        let pushed = pushTypeScopeIfMatching(name: name, modifiers: modifiers,
                                             keyword: keyword, leftBrace: leftBrace,
                                             isExtension: false)

        // Skip pass 1 — only need actor types from it.
        if collectCustomActorTypesOnly { return .visitChildren }

        // Skip the `actor` keyword case — actor-keyword decls are tracked by
        // `customActorTypes`, not `customActorIsolatorMap`.
        if isActor { return .visitChildren }

        if pushed, let actorName = matchAnyCustomActor(attributes: attributes, includeImported: true) {
            let qualifiedPath = scopeStack.map { $0.name }.joined(separator: ".")
            // First match wins.
            if customActorIsolatorMap[qualifiedPath] == nil {
                customActorIsolatorMap[qualifiedPath] = actorName
            }
        }

        return .visitChildren
    }

    /// Push the type onto the scope stack when `TypeDeclRegex`
    /// (public|internal|open + optional final) matches, the name satisfies `\w+`,
    /// and the body's `{` is on the same source line as the keyword. Returns
    /// whether the push happened so callers can gate side-effects.
    @discardableResult
    private func pushTypeScopeIfMatching(name: String,
                                         modifiers: DeclModifierListSyntax,
                                         keyword: TokenSyntax,
                                         leftBrace: TokenSyntax,
                                         isExtension: Bool) -> Bool {
        if RegexShape.matchesTypeDeclShape(modifiers),
           RegexShape.isWordIdentifier(name),
           RegexShape.opensOnSameLine(keyword: keyword, leftBrace: leftBrace, converter: converter) {
            scopeStack.append(Scope(name: name, isExtension: isExtension))
            scopePushed.append(true)
            return true
        }
        scopePushed.append(false)
        return false
    }

    private func exitTypeDecl() {
        if let pushed = scopePushed.popLast(), pushed {
            scopeStack.removeLast()
        }
    }

    /// MemberKind feeds key construction: `printedName` for func / init and the
    /// bare identifier for var/let.
    private enum MemberKind {
        case function(name: String)
        case initializer
        case property(name: String)
        case `subscript`
    }

    /// Per-decl member emission. Three buckets contributed:
    ///  - actor-isolated (any of @MainActor / @_Concurrency.MainActor / custom actor)
    ///  - main-actor-isolated (subset: only @MainActor / @_Concurrency.MainActor)
    ///  - nonisolated (member has the `nonisolated` modifier)
    private func emitMember(kind: MemberKind, attributes: AttributeListSyntax, modifiers: DeclModifierListSyntax,
                            params: FunctionParameterClauseSyntax?, isAsync: Bool) {
        let isMainActor = hasMainActorAttribute(attributes)
        // Member-level custom-actor matching uses the short-name set AND the imported
        // `@(?:\w+\.)+(?!MainActor\b)(\w*Actor)\b` heuristic — same as type-level
        // `customActorIsolatorMap`. This is a DELIBERATE extension: earlier, member-level
        // detection used only the local short-name set and so missed a member isolated to
        // a global actor imported from another module (e.g. `@OtherModule.SomeActor
        // func work()`). A member isolated to a custom global actor is async from outside
        // that actor's domain exactly like a same-file one, so it must surface as a
        // `Task<T>` API. Same-file actors are still caught first via the local short-name
        // set (`localMatch ?? importedMatch`); the imported fallback only adds the
        // cross-module case the local set cannot see.
        let isCustomActor = matchAnyCustomActor(attributes: attributes, includeImported: true) != nil

        // An `isolated` parameter (`func f(_ a: isolated any Actor)`) isolates the member to
        // whatever actor instance is passed — a third isolation mechanism alongside the
        // MainActor and custom-global-actor attributes, and the only one that carries NO
        // attribute to scan. Its isolation target is dynamic, so it is never main-actor even
        // when some attribute suggests otherwise; treating it as main-actor would annotate a
        // wrapper `@MainActor` and still fail to satisfy the callee's isolation.
        let hasIsolatedParam = hasIsolatedParameter(params)
        let isAnyActor = isMainActor || isCustomActor || hasIsolatedParam
        let isNonisolated = hasNonisolatedModifier(modifiers)

        // Build the printedName according to the decl kind. For func/init, we mirror
        // ExtractPrintedName output: `name(label1:label2:)` or `name()` for zero
        // params (also the no-label / wildcard case).
        let printedName: String
        let isStatic: Bool
        switch kind {
        case .function(let name):
            printedName = buildPrintedName(funcName: name, params: params)
            isStatic = hasStaticModifier(modifiers)
        case .initializer:
            printedName = buildPrintedName(funcName: "init", params: params)
            isStatic = false
        case .property(let name):
            printedName = name
            isStatic = hasStaticModifier(modifiers)
        case .subscript:
            printedName = params.map { AvailabilityWalker.buildPrintedNameForSubscript(params: $0) } ?? "subscript()"
            isStatic = hasStaticModifier(modifiers)
        }
        let signature = params.map { AvailabilityWalker.buildParamSignature(params: $0) } ?? ""
        let qualifiedSignature = params.map {
            AvailabilityWalker.buildQualifiedParamSignature(params: $0, isAsync: isAsync)
        } ?? ""

        // Free function and variable path: only a `public`/`open` `func`, `var` or `let`
        // qualifies (the `PublicFuncRegex` shape) — no init/subscript at module scope, no
        // bare/protocol-style unmodified decls at top level. A variable keys by its name, which
        // never carries the parentheses a function's printedName does.
        if scopeStack.isEmpty {
            switch kind {
            case .function, .property: break
            case .initializer, .subscript: return
            }
            guard let access = firstAccessModifier(modifiers),
                  access == "public" || access == "open"
            else { return }
            stage(key: printedName, StagedIsolation(
                signature: signature,
                qualifiedSignature: qualifiedSignature,
                isActorIsolated: isAnyActor,
                isMainActorIsolated: isMainActor && !hasIsolatedParam,
                isNonisolated: isNonisolated))
            return
        }

        let qualifiedType = scopeStack.map { $0.name }.joined(separator: ".")
        stage(key: "\(isStatic ? "static " : "")\(qualifiedType).\(printedName)", StagedIsolation(
            signature: signature,
            qualifiedSignature: qualifiedSignature,
            isActorIsolated: isAnyActor,
            isMainActorIsolated: isMainActor && !hasIsolatedParam,
            isNonisolated: isNonisolated))
    }

    private func stage(key: String, _ isolation: StagedIsolation) {
        stagedMembers[key, default: []].append(isolation)
    }

    /// Writes each staged family into the three fact sets (contract item 1).
    private func writeFamilies() {
        for (key, members) in stagedMembers {
            writeFamily(key: key, members: members, fact: \.isActorIsolated, into: &actorIsolatedMembers)
            writeFamily(key: key, members: members, fact: \.isMainActorIsolated, into: &mainActorIsolatedMembers)
            writeFamily(key: key, members: members, fact: \.isNonisolated, into: &nonisolatedMembers)
        }
    }

    private func writeFamily(key: String, members: [StagedIsolation],
                             fact: KeyPath<StagedIsolation, Bool>, into set: inout Set<String>) {
        let holding = members.filter { $0[keyPath: fact] }.count
        if holding == 0 { return }
        if holding == members.count {
            set.insert(key)
            return
        }
        set.insert("\(key)|\(ActorIsolationWalker.familyMarker)")
        for (signature, siblings) in Dictionary(grouping: members, by: \.signature) {
            if siblings.allSatisfy({ $0[keyPath: fact] }) {
                set.insert("\(key)|\(signature)")
            } else if !siblings.contains(where: { $0[keyPath: fact] }) {
                set.insert("\(key)|!\(signature)")
            } else {
                // The plain signature drops `inout` and the qualifiers, so `f(_: inout Int32)`
                // and `f(_: Int32)` share it; the qualified one tells them apart.
                let marker = AvailabilityWalker.qualifiedSignatureMarker
                for (qualified, twins) in Dictionary(grouping: siblings, by: \.qualifiedSignature) {
                    if twins.allSatisfy({ $0[keyPath: fact] }) {
                        set.insert("\(key)|\(marker)\(qualified)")
                    } else if !twins.contains(where: { $0[keyPath: fact] }) {
                        set.insert("\(key)|!\(marker)\(qualified)")
                    }
                }
            }
        }
    }

    /// Marks a family whose declarations disagree on a fact; the reader then looks the member up
    /// by its signature. Matches `SignatureFactsWalker`'s ambiguous-family marker.
    static let familyMarker = "*"

    /// `static` or `class`: the member belongs to the type, not to an instance.
    private func hasStaticModifier(_ modifiers: DeclModifierListSyntax) -> Bool {
        modifiers.contains { $0.name.text == "static" || $0.name.text == "class" }
    }

    /// True when any parameter carries the `isolated` specifier. The specifier sits inside the
    /// parameter's type (`AttributedTypeSyntax`), so it reads as a leading word of the type text
    /// rather than as a modifier on the declaration. Requiring a following type rules out a
    /// parameter whose type is merely *named* `isolated`.
    private func hasIsolatedParameter(_ params: FunctionParameterClauseSyntax?) -> Bool {
        guard let params else { return false }
        for param in params.parameters {
            if param.type.dottedDescription.hasPrefix("isolated ") {
                return true
            }
        }
        return false
    }

    private func hasMainActorAttribute(_ attributes: AttributeListSyntax) -> Bool {
        for element in attributes {
            guard case .attribute(let attribute) = element else { continue }
            let typeName = attribute.attributeName.dottedDescription
            if typeName == "MainActor" || typeName == "_Concurrency.MainActor" {
                return true
            }
        }
        return false
    }

    /// Match attribute against either the local short-name set or, optionally, the
    /// imported `(\w+\.)+(?!MainActor\b)\w*Actor` heuristic. Returns the matched
    /// actor's leaf identifier.
    ///
    /// - parameter includeImported: when true, falls back to the imported pattern
    ///   after the local short-name set fails. Enabled by BOTH the type-level
    ///   `customActorIsolatorMap` and member-level `actorIsolatedMembers` detection so a
    ///   member isolated to an imported custom global actor is recognized as actor-isolated.
    private func matchAnyCustomActor(attributes: AttributeListSyntax, includeImported: Bool) -> String? {
        var localMatch: String? = nil
        var importedMatch: String? = nil

        for element in attributes {
            guard case .attribute(let attribute) = element else { continue }
            let typeName = attribute.attributeName.dottedDescription

            // Skip MainActor — handled separately and excluded by both regexes.
            if typeName == "MainActor" || typeName == "_Concurrency.MainActor" { continue }

            // Local-actor regex: `@(?:\w+\.)?(<short_name>)\b`. Accept both bare
            // (`@MyActor`) and one-segment-prefixed (`@Module.MyActor`).
            if let leaf = leafIdentifier(of: typeName), customActorShortNames.contains(leaf) {
                if isQualifiedWithSinglePrefixOrBare(typeName) && localMatch == nil {
                    localMatch = leaf
                }
            }

            // Imported pattern: `@(?:\w+\.)+(?!MainActor\b)(\w*Actor)\b` — requires AT
            // LEAST one `Module.` prefix and a leaf ending in `Actor`. The negative
            // lookahead excludes `MainActor`, which is handled separately.
            if includeImported && importedMatch == nil {
                if let leaf = qualifiedLeafEndingInActor(typeName), leaf != "MainActor" {
                    importedMatch = leaf
                }
            }
        }

        // Priority: local (same-module) match wins over imported.
        return localMatch ?? importedMatch
    }

    /// Last `.`-separated component of a typeName, or the whole string when there
    /// is no dot. Returns nil for empty inputs.
    private func leafIdentifier(of typeName: String) -> String? {
        if let lastDot = typeName.lastIndex(of: ".") {
            let leaf = String(typeName[typeName.index(after: lastDot)...])
            return leaf.isEmpty ? nil : leaf
        }
        return typeName.isEmpty ? nil : typeName
    }

    /// True when `typeName` is bare (no dot) or has exactly one prefix segment
    /// (`Module.Name`). Matches `(?:\w+\.)?` — zero or one prefix component.
    private func isQualifiedWithSinglePrefixOrBare(_ typeName: String) -> Bool {
        var dotCount = 0
        for ch in typeName where ch == "." { dotCount += 1 }
        return dotCount <= 1
    }

    /// True when `typeName` matches `(?:\w+\.)+(?!MainActor\b)(\w*Actor)\b`:
    /// at least one `.` prefix component and a leaf ending in `Actor`. Returns
    /// the leaf identifier when matched, else nil.
    private func qualifiedLeafEndingInActor(_ typeName: String) -> String? {
        guard let lastDot = typeName.lastIndex(of: ".") else { return nil }
        let leaf = String(typeName[typeName.index(after: lastDot)...])
        // \w* before Actor: leaf is ALL word chars and ends with `Actor`.
        guard !leaf.isEmpty, leaf.hasSuffix("Actor") else { return nil }
        for ch in leaf where !(ch.isLetter || ch.isNumber || ch == "_") {
            return nil
        }
        return leaf
    }

    private func hasNonisolatedModifier(_ modifiers: DeclModifierListSyntax) -> Bool {
        for modifier in modifiers {
            // `nonisolated` plain or `nonisolated(unsafe)` — both have name == "nonisolated".
            // `nonisolated(unsafe)` opts a stored variable out of its type's isolation exactly as
            // `nonisolated` does (Swift only stops checking its accesses), so a caller on any
            // thread reads and writes it synchronously, and it is recorded as nonisolated too.
            if modifier.name.text == "nonisolated" {
                return true
            }
        }
        return false
    }

    private func firstAccessModifier(_ modifiers: DeclModifierListSyntax) -> String? {
        for modifier in modifiers {
            let text = modifier.name.text
            if text == "public" || text == "internal" || text == "open" {
                return text
            }
        }
        return nil
    }

    /// Builds the `printedName` form (e.g., `foo(_:bar:)`) for a function or init
    /// declaration. Mirrors `ExtractPrintedName` semantics — uses the EXTERNAL label
    /// for each parameter, falling back to `_` when the external is `_` or absent.
    /// Returns `name()` for zero params or no first-name parameters.
    private func buildPrintedName(funcName: String, params: FunctionParameterClauseSyntax?) -> String {
        guard let params = params else { return "\(funcName)()" }
        let paramList = params.parameters
        if paramList.isEmpty {
            return "\(funcName)()"
        }
        var labels: [String] = []
        for param in paramList {
            // FunctionParameter.firstName is the external label (`_` for unlabeled);
            // SwiftSyntax represents an explicit `_` as the firstName token text "_".
            // ExtractPrintedName uses `words.Split(' ').First()` of the
            // before-colon text, which IS the external label in source order.
            let firstName = param.firstName.text
            if firstName.isEmpty { continue }
            labels.append(firstName)
        }
        if labels.isEmpty {
            return "\(funcName)()"
        }
        return "\(funcName)(\(labels.map { "\($0):" }.joined()))"
    }
}

/// Output bag for the cluster — five facts plus a sentinel telling the host whether
/// any custom actors were observed (which affects how `actorIsolatedMembers` matches).
struct ActorIsolationResult {
    let actorIsolatedMembers: [String]
    let mainActorIsolatedMembers: [String]
    let nonisolatedMembers: [String]
    let customActorTypes: [String]
    let customActorIsolatorMap: [String: String]
}
