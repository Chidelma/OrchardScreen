// Local helper for the promise subcommand. The original clipboard stays in the guardian's memory.
import AppKit
import UniformTypeIdentifiers

typealias Flavor = NSPasteboard.PasteboardType
let board = NSPasteboard.general

struct Failure: Error { let reason: String; init(_ reason: String) { self.reason = reason } }

func fileType(_ type: Flavor) -> Bool {
    let name = type.rawValue.lowercased()
    return UTType(type.rawValue)?.conforms(to: .fileURL) == true ||
        name.contains("file-url") || name.contains("filepromise") || name.contains("promised-file") ||
        name.contains("filenames") || name.contains("filecontents") || name.contains("file-list")
}

func types(_ item: NSPasteboardItem) -> [String] { item.types.map { $0.rawValue } }

func duplicate(_ item: NSPasteboardItem) throws -> NSPasteboardItem {
    let copy = NSPasteboardItem()
    for type in item.types {
        guard let data = item.data(forType: type), copy.setData(data, forType: type),
              copy.data(forType: type) == data else { throw Failure("incomplete item; save aborted") }
    }
    guard copy.types == item.types else { throw Failure("cannot preserve item flavors") }
    return copy
}

final class Guardian {
    var saved: [NSPasteboardItem]?
    var generation: Int?
    var expectedData: Data?
    var expectedType: Flavor = .string
    var pending: String?
    var dirty = false

    func save() throws -> String {
        let before = board.changeCount
        let items = board.pasteboardItems ?? []
        let allTypes = board.types ?? []
        if allTypes.contains(where: fileType) || items.contains(where: { $0.types.contains(where: fileType) }) ||
            board.canReadObject(forClasses: [NSURL.self], options: [.urlReadingFileURLsOnly: true]) {
            throw Failure("file clipboard; save aborted")
        }
        let copies = try items.map { source in
            guard !source.types.isEmpty else { throw Failure("item has no restorable flavors") }
            return try duplicate(source)
        }
        // The general board also lists legacy aliases derived from item types. Writing the copies to a
        // scratch board shows whether restoring them brings back every listed type.
        let scratch = NSPasteboard.withUniqueName()
        defer { scratch.releaseGlobally() }
        scratch.clearContents()
        let trial = try copies.map(duplicate)
        guard (trial.isEmpty || scratch.writeObjects(trial)), Set(allTypes).isSubset(of: Set(scratch.types ?? [])) else {
            throw Failure("clipboard has types a restore would not bring back")
        }
        guard board.changeCount == before else { throw Failure("clipboard changed during save") }
        saved = copies
        generation = before
        return "saved items=\(copies.count) count=\(before)"
    }

    func check() throws {
        guard saved != nil, generation == board.changeCount else { throw Failure("clipboard ownership changed") }
    }

    // The fresh UTI identifies this particular remote write even if the send failed after reaching the Mac.
    func recognize(localWrite: Bool = false) -> Bool {
        guard let tag = pending else { return false }
        let count = board.changeCount
        guard (localWrite || count != generation), let items = board.pasteboardItems, items.count == 1 else { return false }
        // Unique test bytes also identify a direct write if the Agent dropped the marker.
        let matches = types(items[0]).contains(tag) ||
            (expectedData.map { items[0].data(forType: expectedType) == $0 } ?? false)
        guard matches, board.changeCount == count else { return false }
        generation = count
        dirty = true
        pending = nil
        expectedData = nil
        return true
    }

    func restore() throws -> String {
        _ = recognize()
        guard dirty else { return "clipboard untouched" }
        guard generation == board.changeCount else { return "clipboard changed; left current contents alone" }
        guard let saved else { throw Failure("snapshot unavailable") }
        let copies = try saved.map(duplicate)
        guard generation == board.changeCount else { return "clipboard changed; left current contents alone" }
        board.clearContents()
        if !copies.isEmpty && !board.writeObjects(copies) { throw Failure("restore failed") }
        generation = board.changeCount
        dirty = false
        pending = nil
        expectedData = nil
        return "restored items=\(saved.count) count=\(board.changeCount)"
    }

    func command(_ args: [String]) throws -> String {
        switch args.first {
        case "save": return try save()
        case "check": try check(); return "count=\(board.changeCount)"
        case "arm" where args.count == 2 || args.count == 3:
            try check()
            pending = args[1]
            expectedType = .string
            expectedData = args.count == 3 ? Data(args[2].utf8) : nil
            return "armed"
        case "arm-image" where args.count == 3:
            try check()
            guard let data = Data(base64Encoded: args[2]) else { throw Failure("invalid expected PNG") }
            pending = args[1]
            expectedType = .png
            expectedData = data
            return "armed"
        case "observe" where args.count == 4:
            let before = generation
            let deadline = ProcessInfo.processInfo.systemUptime + 3
            repeat {
                if recognize() {
                    try check()
                    guard let item = board.pasteboardItems?.first else { throw Failure("missing test item") }
                    let type = Flavor(args[1])
                    let textOK = item.data(forType: .string) == Data(args[2].utf8)
                    let present = item.types.contains(type)
                    let expected = args[3] == "one" ? Data([1]) : Data()
                    let markerOK = present && item.data(forType: type) == expected
                    try check()
                    return "installed count=\(board.changeCount) text=\(textOK) marker=\(present) markerBytesMatch=\(markerOK)"
                }
                guard board.changeCount == before else { throw Failure("unrecognized clipboard change; stop") }
                Thread.sleep(forTimeInterval: 0.02)
            } while ProcessInfo.processInfo.systemUptime < deadline
            try check()
            return "unchanged count=\(board.changeCount)"
        case "enumerate":
            let deadline = ProcessInfo.processInfo.systemUptime + 3
            while !recognize() {
                if ProcessInfo.processInfo.systemUptime >= deadline { throw Failure("declaration was not observed") }
                Thread.sleep(forTimeInterval: 0.02)
            }
            try check()
            let names = (board.pasteboardItems ?? []).flatMap(types)
            try check()
            return "count=\(board.changeCount) types=\(names.joined(separator: ","))"
        case "check-marker" where args.count == 2:
            try check()
            guard board.pasteboardItems?.first?.data(forType: Flavor(args[1])) == Data([1]) else {
                throw Failure("direct write marker bytes differ")
            }
            try check()
            return "marker matches"
        case "write" where args.count == 3:
            let item = NSPasteboardItem()
            let data = Data(args[2].utf8)
            guard item.setData(data, forType: Flavor(args[1])), item.setData(data, forType: .string) else {
                throw Failure("cannot construct test item")
            }
            try check()
            generation = board.clearContents()
            dirty = true
            guard board.writeObjects([item]) else { throw Failure("test write failed") }
            pending = args[1]
            guard recognize(localWrite: true) else { throw Failure("test item ownership uncertain") }
            return "wrote count=\(board.changeCount)"
        case "restore": return try restore()
        default: throw Failure("unknown helper command")
        }
    }
}

if CommandLine.arguments.count >= 4 && ["read", "read-base64"].contains(CommandLine.arguments[1]) {
    let start = ProcessInfo.processInfo.systemUptime
    let item = board.pasteboardItems?.first
    let ownsItem = CommandLine.arguments.count == 4 || item?.types.contains(Flavor(CommandLine.arguments[4])) == true
    let data = ownsItem ? item?.data(forType: Flavor(CommandLine.arguments[2])) : nil
    let elapsed = (ProcessInfo.processInfo.systemUptime - start) * 1000
    let expected = CommandLine.arguments[1] == "read-base64" ? Data(base64Encoded: CommandLine.arguments[3]) : Data(CommandLine.arguments[3].utf8)
    let result = data.map { "data bytes=\($0.count) marker=\($0 == expected)" } ?? "nil"
    print(String(format: "%@ latency=%.1fms", result, elapsed))
} else {
    let guardBoard = Guardian()
    while let line = readLine() {
        do { print("OK " + (try guardBoard.command(line.split(separator: " ").map(String.init)))) }
        catch { print("ERROR " + ((error as? Failure)?.reason ?? "pasteboard error")) }
        fflush(stdout)
    }
    // EOF also covers a probe process that died before requesting cleanup.
    do { let outcome = try guardBoard.restore(); if guardBoard.saved != nil { fputs("guardian EOF: \(outcome)\n", stderr) } }
    catch { fputs("guardian EOF: restore failed\n", stderr); exit(1) }
}
