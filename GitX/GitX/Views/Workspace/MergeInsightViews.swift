import SwiftUI

struct MergeInsightLoader: ViewModifier {
    let model: RepositoryWorkspaceModel

    func body(content: Content) -> some View {
        let options = model.mergeOptions
        let input = MergeInsights.Input(
            path: model.repository.path, branches: options.enabled ? model.branches : [],
            project: options.enabled && options.github ? GitHubProject(model.statusSummary.remoteURL) : nil,
            refresh: model.mergeInsights.refresh
        )
        content
            .task(id: input) { await model.mergeInsights.load(input, model: model) }
            .onChange(of: options.lines) { _, value in
                model.mergeInsights.updateGraph(rows: model.graphRows, showLines: value)
            }
            .onChange(of: options.hideMerged) { _, _ in model.mergeInsights.revealHidden = false }
    }
}

struct MergeBranchHeader: View {
    let model: RepositoryWorkspaceModel
    @Environment(\.appLanguage) private var lang

    var body: some View {
        let insights = model.mergeInsights
        HStack(spacing: 10) {
            Text(lang.t("本地分支 (\(model.displayedLocalBranches.count))", "Local Branches (\(model.displayedLocalBranches.count))"))
                .font(.system(size: 13.5, weight: .semibold))
            if model.mergeOptions.enabled {
                if model.mergeOptions.hideMerged {
                    Button(insights.revealHidden ? lang.t("隐藏已合并", "Hide Merged") : lang.t("显示全部", "Show All")) {
                        insights.revealHidden.toggle()
                    }.buttonStyle(.link)
                }
                Spacer()
                if insights.loading {
                    ProgressView().controlSize(.small)
                } else if insights.offline {
                    Text(lang.t("PR 查询失败，仅使用本地记录", "PR lookup failed · local records only"))
                        .font(.caption).foregroundStyle(.secondary)
                }
                Button {
                    Task {
                        await model.loadBranchesAndMeta(force: true)
                        insights.refresh += 1
                    }
                } label: {
                    Label(lang.t("刷新合并状态", "Refresh Merge Status"), systemImage: "arrow.clockwise")
                }
                .disabled(insights.loading)
                .buttonStyle(GlassSecondaryButtonStyle(size: .compact))
            }
        }
    }
}

struct MergeBadge: View {
    enum Style { case branch, compact, graph, rail }
    let model: RepositoryWorkspaceModel
    let info: BranchMerge
    let style: Style
    var branch: String? = nil
    @State private var showing = false
    @Environment(\.colorScheme) private var scheme
    @Environment(\.appLanguage) private var lang

    private var title: String {
        switch info.state {
        case .merged: return info.record == nil ? lang.t("已包含", "Included") : lang.t("已合并", "Merged")
        case .advanced: return lang.t("合并后有新提交", "New commits since merge")
        case .unverified: return lang.t("待核实", "Unverified")
        }
    }

    private var summary: String {
        var parts = [String]()
        if style == .branch { parts.append(title) }
        if model.mergeOptions.methods && info.method != .unspecified && info.method != .native {
            parts.append(info.method.rawValue)
        }
        if model.mergeOptions.numbers, let pr = info.record { parts.append("#\(pr.number)") }
        return parts.isEmpty ? title : parts.joined(separator: " · ")
    }

    private var hint: String {
        guard let pr = info.record else {
            return lang.t("Git 已确认此分支的提交包含在 \(info.target) 中", "Git confirms this branch is reachable from \(info.target)")
        }
        var lines = ["\(title) · \(info.method.rawValue) #\(pr.number)", "\(pr.source) → \(pr.target)",
                     "\(pr.head.prefix(7)) → \(pr.result.prefix(7))"]
        if let count = info.commitCount {
            lines.append(lang.t("原始提交数 \(count)", "Original commits \(count)"))
        }
        if info.virtual && model.mergeOptions.lines {
            lines.append(lang.t("虚线表示 PR 关联，点击查看详情", "Dashed PR link · click for details"))
        }
        return lines.joined(separator: "\n")
    }

    private var icon: String {
        switch info.state {
        case .merged: return "checkmark.circle.fill"
        case .advanced: return "arrow.up.circle.fill"
        case .unverified: return "questionmark.circle"
        }
    }

    var body: some View {
        Button { showing.toggle() } label: {
            switch style {
            case .rail:
                Color.clear.frame(width: 12).contentShape(Rectangle())
            case .compact:
                Image(systemName: icon).font(.system(size: 11))
                    .foregroundStyle(info.state == .merged ? Color.green : .orange)
            case .graph, .branch:
                StatusBadgePill(text: summary, icon: icon, tint: info.state == .merged ? (scheme == .dark ? Color.cyan : Color(hex: 0x087F86)) : .orange)
                    .fixedSize()
            }
        }
        .buttonStyle(.plain)
        .accessibilityLabel(hint)
        .help(hint)
        .popover(isPresented: $showing) { details }
    }

    private var details: some View {
        VStack(alignment: .leading, spacing: 9) {
            Label(title, systemImage: icon).font(.headline)
            if let pr = info.record {
                Text("\(pr.source) → \(pr.target)").font(.system(.body, design: .monospaced))
                Text("\(info.method.rawValue) #\(pr.number)  ·  \(pr.mergedAt.prefix(10))")
                if let count = info.commitCount {
                    Text(lang.t("合并时包含 \(count) 个提交", "Original commits: \(count)"))
                }
                Text("\(pr.head.prefix(10)) → \(pr.result.prefix(10))")
                    .font(.system(.callout, design: .monospaced)).textSelection(.enabled)
                if info.virtual && model.mergeOptions.lines {
                    Text(lang.t("虚线连接 PR 来源和合并结果，不改变 Git 父子关系。",
                                "The dashed line links the PR head and result without changing Git ancestry."))
                } else if info.state == .unverified {
                    Text(lang.t("当前分支或目标历史与 PR 记录无法核对。请先抓取并检查分支。",
                                "The branch or target history could not be verified. Fetch and review the refs."))
                }
                if model.mergeInsights.offline {
                    Text(lang.t("正在使用本地缓存的 PR 记录", "Using cached PR data")).foregroundStyle(.secondary)
                }
                HStack {
                    if let url = pr.url { Link(lang.t("查看 PR", "Open PR"), destination: url) }
                    Spacer()
                    if info.state != .unverified {
                        Button(lang.t("查看代码差异", "Compare Changes")) {
                            showing = false
                            model.openCompare(base: endpoint(pr.head), target: endpoint(pr.result))
                        }
                        .buttonStyle(GlassSecondaryButtonStyle(size: .compact))
                    }
                }
            } else {
                Text(hint)
            }
            Divider()
            Text(advice).font(.callout).foregroundStyle(.secondary)
        }
        .fixedSize(horizontal: false, vertical: true)
        .frame(width: 310, alignment: .leading)
        .padding(16)
    }

    private func endpoint(_ sha: String) -> CompareEndpoint {
        CompareEndpoint(kind: .commit, ref: sha, displayName: String(sha.prefix(10)), subtitle: nil)
    }

    private var advice: String {
        guard info.state == .merged, let name = branch ?? info.record?.source else {
            return lang.t("请保留分支，先检查未合并的工作。", "Keep the branch and review the outstanding work.")
        }
        if let tree = model.worktreeByBranch[name] {
            if let dirty = tree.dirtyCount, dirty > 0 {
                return lang.t("工作树有 \(dirty) 项未提交修改，请先保留。", "Keep the worktree. It has \(dirty) uncommitted changes.")
            }
            return lang.t("工作树仍在使用该分支。清理前请检查工作树状态和本地提交。",
                          "A worktree uses this branch. Review its changes and local commits before cleanup.")
        }
        return lang.t("如已完成开发，可在核对本地提交与工作树后手动清理。", "If finished, review local commits and worktrees before manual cleanup.")
    }
}
