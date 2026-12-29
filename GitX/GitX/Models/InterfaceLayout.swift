import SwiftUI

enum LayoutPreset: String, Codable, CaseIterable, Identifiable, Sendable {
    case small, medium, standard, large, custom
    var id: Self { self }

    func title(_ lang: AppLanguage) -> String {
        switch self {
        case .small: lang.t("小", "Small")
        case .medium: lang.t("中", "Medium")
        case .standard: lang.t("默认", "Default")
        case .large: lang.t("大", "Large")
        case .custom: lang.t("自定义", "Custom")
        }
    }
}

enum LayoutMetric: String, CaseIterable, Identifiable, Sendable {
    case title, sectionGap, body, rowGap, detail, detailGap, subject, historyGap, code, codeGap
    var id: Self { self }

    static let pairs: [(font: Self, spacing: Self)] = [
        (.title, .sectionGap), (.body, .rowGap), (.detail, .detailGap),
        (.subject, .historyGap), (.code, .codeGap)
    ]

    var isFont: Bool {
        switch self {
        case .title, .body, .detail, .subject, .code: true
        default: false
        }
    }

    var range: ClosedRange<Int> { isFont ? 80...125 : 40...160 }

    func title(_ lang: AppLanguage) -> String {
        switch self {
        case .title: lang.t("标题字号", "Title size")
        case .sectionGap: lang.t("区块间距", "Section spacing")
        case .body: lang.t("正文字号", "Body size")
        case .rowGap: lang.t("列表间距", "Row spacing")
        case .detail: lang.t("说明字号", "Description size")
        case .detailGap: lang.t("说明间距", "Description gap")
        case .subject: lang.t("提交描述字号", "Commit subject size")
        case .historyGap: lang.t("提交行距", "Commit spacing")
        case .code: lang.t("代码字号", "Code size")
        case .codeGap: lang.t("代码行距", "Code spacing")
        }
    }
}

/// Percentages preserve the size hierarchy and the original layout at 100%.
struct InterfaceLayout: Codable, Equatable, Sendable {
    var preset: LayoutPreset = .standard
    private var custom: [String: Int] = [:]

    init() {}

    mutating func select(_ next: LayoutPreset) {
        if next == .custom && custom.isEmpty {
            custom = snapshot()
        }
        preset = next
    }

    private func snapshot() -> [String: Int] {
        Dictionary(uniqueKeysWithValues: LayoutMetric.allCases.map { ($0.rawValue, self[$0]) })
    }

    subscript(_ key: LayoutMetric) -> Int {
        get {
            switch preset {
            case .small: return key.isFont ? 85 : 50
            case .medium: return key.isFont ? 93 : 75
            case .standard: return 100
            case .large: return key.isFont ? 112 : 125
            case .custom:
                return min(key.range.upperBound, max(key.range.lowerBound, custom[key.rawValue] ?? 100))
            }
        }
        set {
            if preset != .custom {
                custom = snapshot()
                preset = .custom
            }
            custom[key.rawValue] = min(key.range.upperBound, max(key.range.lowerBound, newValue))
        }
    }

    private func scale(_ base: CGFloat, _ key: LayoutMetric) -> CGFloat {
        base * CGFloat(self[key]) / 100
    }

    func title(_ base: CGFloat) -> CGFloat { scale(base, .title) }
    func body(_ base: CGFloat) -> CGFloat { max(min(base, 9), scale(base, .body)) }
    func detail(_ base: CGFloat) -> CGFloat { max(min(base, 9), scale(base, .detail)) }
    func section(_ base: CGFloat) -> CGFloat { scale(base, .sectionGap) }
    func row(_ base: CGFloat) -> CGFloat { scale(base, .rowGap) }
    func detailGap(_ base: CGFloat) -> CGFloat { scale(base, .detailGap) }

    // Scale the whitespace separately from the text so tight rows can still fit large fonts.
    func subject(_ base: CGFloat) -> CGFloat { scale(base, .subject) }
    var subjectSize: CGFloat { subject(12) }
    func historyGap(_ base: CGFloat) -> CGFloat { scale(base, .historyGap) }
    var historyRowHeight: CGFloat {
        (max(20, subjectSize * 1.5, detail(11.5) * 1.5) + historyGap(14)).rounded()
    }
    func codeGap(_ base: CGFloat) -> CGFloat { scale(base, .codeGap) }
    var codeSize: CGFloat { scale(12, .code) }
    var codeRowHeight: CGFloat { (codeSize * 1.35 + codeGap(5.8)).rounded() }
}

extension EnvironmentValues {
    @Entry var interfaceLayout = InterfaceLayout()
}
