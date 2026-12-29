import SwiftUI

struct InterfaceLayoutSettings: View {
    @Environment(AppStore.self) private var store
    @Environment(\.appLanguage) private var lang
    @State private var dragging = false

    private var layout: InterfaceLayout { store.settings.interfaceLayout }

    var body: some View {
        VStack(spacing: 8) {
            VStack(spacing: 4) {
                GlassPillSegmentedControl(
                    options: LayoutPreset.allCases,
                    selection: Binding(get: { layout.preset }, set: { preset in
                        var next = layout
                        next.select(preset)
                        store.setInterfaceLayout(next)
                    }),
                    label: { $0.title(lang) },
                    fullWidth: true
                )

                preview
            }
            .glassCard(cornerRadius: 16, padding: 9)

            VStack(spacing: 6) {
                HStack {
                    Text(lang.t("精细调整", "Fine-tune"))
                        .font(.system(size: 13, weight: .semibold))
                    Spacer()
                    Text(lang.t("调节后自动保存为自定义", "Adjustments are saved as Custom"))
                        .font(.system(size: 11))
                        .foregroundStyle(.secondary)
                }
                Grid(horizontalSpacing: 24, verticalSpacing: 5) {
                    ForEach(LayoutMetric.pairs, id: \.font) { pair in
                        GridRow {
                            slider(pair.font)
                            slider(pair.spacing)
                        }
                    }
                }
            }
            .glassCard(cornerRadius: 16, padding: 11)
        }
        .onDisappear { finishDrag() }
    }

    private var preview: some View {
        HStack(spacing: 14) {
            VStack(alignment: .leading, spacing: layout.section(5)) {
                Text(lang.t("文件变更", "Changes"))
                    .font(.system(size: layout.title(14), weight: .bold))
                VStack(alignment: .leading, spacing: layout.detailGap(3)) {
                    Text("BranchList.swift")
                        .font(.system(size: layout.body(12), weight: .medium))
                    Text("Views / Branches")
                        .font(.system(size: layout.detail(11)))
                        .foregroundStyle(.secondary)
                }
                .padding(.vertical, layout.row(5))
                .padding(.horizontal, 9)
                .frame(maxWidth: .infinity, alignment: .leading)
                .background(Color.secondary.opacity(0.08), in: RoundedRectangle(cornerRadius: 8))
            }
            .frame(maxWidth: .infinity, alignment: .leading)
            Divider().frame(height: 78)
            VStack(alignment: .leading, spacing: 0) {
                Text(lang.t("优化分支搜索", "Improve branch search"))
                    .font(.system(size: layout.subjectSize))
                    .frame(height: layout.historyRowHeight)
                    .padding(.horizontal, 9)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .background(Color.accentColor.opacity(0.09), in: RoundedRectangle(cornerRadius: 8))
                ForEach(["- showAll()", "+ filter(query)"], id: \.self) { line in
                    Text(line)
                        .font(.system(size: layout.codeSize, design: .monospaced))
                        .foregroundStyle(line.hasPrefix("+") ? Color.green : .red)
                        .padding(.leading, 9)
                        .frame(height: layout.codeRowHeight)
                }
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
        .lineLimit(1)
        .frame(height: 108)
        .padding(.horizontal, 6)
        .accessibilityElement(children: .combine)
        .accessibilityLabel(lang.t("实时预览", "Live preview"))
    }

    private func slider(_ key: LayoutMetric) -> some View {
        let value = layout[key]
        let title = key.title(lang)
        return VStack(spacing: 1) {
            HStack(spacing: 6) {
                Text(title).font(.system(size: 12, weight: .medium))
                Spacer()
                Text("\(value)%")
                    .monospacedDigit()
                    .font(.system(size: 11))
                    .foregroundStyle(value == 100 ? Color.secondary : .accentColor)
                Button {
                    var next = layout
                    next[key] = 100
                    store.setInterfaceLayout(next)
                } label: {
                    Image(systemName: "arrow.counterclockwise")
                        .font(.system(size: 11, weight: .medium))
                        .frame(width: 20, height: 18)
                        .contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .disabled(value == 100)
                .help(lang.t("恢复\(title)至 100%", "Reset \(title) to 100%"))
                .accessibilityLabel(lang.t("恢复\(title)", "Reset \(title)"))
            }
            Slider(value: Binding(
                get: { Double(layout[key]) },
                set: { amount in
                    var next = layout
                    next[key] = Int(amount.rounded())
                    store.setInterfaceLayout(next, persist: !dragging)
                }
            ), in: Double(key.range.lowerBound)...Double(key.range.upperBound)) { editing in
                if editing { dragging = true } else { finishDrag() }
            }
            .controlSize(.small)
            .accessibilityLabel(title)
            .accessibilityValue("\(value)%")
        }
    }

    private func finishDrag() {
        guard dragging else { return }
        dragging = false
        store.setInterfaceLayout(layout)
    }
}
