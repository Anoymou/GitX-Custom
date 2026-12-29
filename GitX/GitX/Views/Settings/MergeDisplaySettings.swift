import SwiftUI

struct MergeDisplaySettings: View {
    @Environment(\.interfaceLayout) private var metrics
    @Binding var options: MergeDisplayOptions
    @Environment(\.appLanguage) private var lang

    var body: some View {
        VStack(alignment: .leading, spacing: metrics.row(12)) {
            Label(lang.t("提交图与分支", "Commit Graph & Branches"), systemImage: "arrow.triangle.branch")
                .font(.system(size: metrics.title(14), weight: .semibold))
            Toggle(lang.t("智能识别已合并分支", "Detect merged branches"), isOn: $options.enabled)
            Group {
                Toggle(lang.t("查询 GitHub 公开 PR", "Check public GitHub PRs"), isOn: $options.github)
                Text(lang.t(
                    "仅对 github.com 的 origin 查询最近关闭的 100 个 PR。使用仓库名称匿名请求，合并记录缓存在本机。",
                    "For github.com origins, GitX requests the last 100 updated closed PRs by repository name without credentials. Merge records are cached locally."
                ))
                .font(.system(size: metrics.detail(11)))
                .foregroundStyle(.secondary)
                .fixedSize(horizontal: false, vertical: true)
                Toggle(lang.t("显示虚拟合并虚线", "Show dashed virtual merge links"), isOn: $options.lines)
                    .disabled(!options.github)
                Toggle(lang.t("显示 PR 编号", "Show PR numbers"), isOn: $options.numbers)
                    .disabled(!options.github)
                Toggle(lang.t("显示合并方式", "Show merge method"), isOn: $options.methods)
                Toggle(lang.t("隐藏已合并的空闲本地分支", "Hide merged local branches not in use"), isOn: $options.hideMerged)
            }
            .disabled(!options.enabled)
        }
        .toggleStyle(.switch)
        .font(.system(size: metrics.body(13)))
        .frame(maxWidth: .infinity, alignment: .leading)
        .glassCard(cornerRadius: 18, padding: 16)
    }
}
