import AppKit

/// Reuse font objects across visible cells and use their actual glyph width for horizontal scrolling.
struct CodeTypography {
    static let standard = CodeTypography()

    let font: NSFont
    let numberFont: NSFont
    let prefixFont: NSFont
    let charAdvance: CGFloat
    let rowHeight: CGFloat

    init(_ layout: InterfaceLayout = InterfaceLayout()) {
        let size = layout.codeSize
        font = .monospacedSystemFont(ofSize: size, weight: .regular)
        numberFont = .monospacedSystemFont(ofSize: min(12, size * 11 / 12), weight: .regular)
        prefixFont = .monospacedSystemFont(ofSize: size - 0.5, weight: .semibold)
        charAdvance = ("MMMMMMMMMM" as NSString).size(withAttributes: [.font: font]).width / 10
        rowHeight = layout.codeRowHeight
    }

    func matches(_ layout: InterfaceLayout) -> Bool {
        font.pointSize == layout.codeSize && rowHeight == layout.codeRowHeight
    }

    var textOriginY: CGFloat { max(0, (rowHeight - font.pointSize * 1.25) / 2) }
}

extension NSTableView {
    /// Keep the selected lines and scroll anchor when only the typography changed.
    func refreshCodeTypography() {
        guard numberOfRows > 0 else { return }
        let top = rows(in: visibleRect).location
        let anchor = top < numberOfRows ? rect(ofRow: top) : .zero
        let fraction = anchor.height > 0 ? (visibleRect.minY - anchor.minY) / anchor.height : 0
        NSAnimationContext.runAnimationGroup { context in
            context.duration = 0
            noteHeightOfRows(withIndexesChanged: IndexSet(integersIn: 0..<numberOfRows))
        }
        if top != NSNotFound, top < numberOfRows, let clip = enclosingScrollView?.contentView {
            let row = rect(ofRow: top)
            clip.scroll(to: NSPoint(x: clip.bounds.minX, y: row.minY + fraction * row.height))
        }
        let visibleRows = rows(in: visibleRect)
        if visibleRows.length > 0 {
            reloadData(forRowIndexes: IndexSet(integersIn: visibleRows.location..<NSMaxRange(visibleRows)),
                       columnIndexes: IndexSet(integer: 0))
        }
    }
}
