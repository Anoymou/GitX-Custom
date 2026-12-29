import AppKit
import SwiftUI

struct MainView: View {
    let session: WindowSession
    @Environment(AppStore.self) private var store
    @Environment(\.colorScheme) private var scheme
    @Environment(\.openWindow) private var openWindow
    @Environment(\.appLanguage) private var lang
    @State private var sidebarWidth: CGFloat = 272
    @State private var dragStartWidth: CGFloat?
    @State private var sidebarSplitSpaceId = UUID()
    @State private var overviewScroll = ScrollActivityTracker()
    @State private var statsScroll = ScrollActivityTracker()

    var body: some View {
        @Bindable var bindableStore = store
        @Bindable var bindableSession = session
        @Bindable var bindableUpdater = store.updater

        ZStack {
            AmbientCanvasBackground(accentIndex: activeAccentIndex)

            GeometryReader { windowGeo in
                let totalWidth = max(1, windowGeo.size.width)
                let totalHeight = max(1, windowGeo.size.height)
                let effectiveSidebarWidth: CGFloat = session.isSidebarVisible
                    ? WorkspaceLayoutMetrics.effectiveSidebarWidth(
                        preferredWidth: sidebarWidth,
                        windowWidth: totalWidth
                    )
                    : 0
                let rightPaneWidth = max(0, totalWidth - effectiveSidebarWidth)

                HStack(spacing: 0) {
                    if session.isSidebarVisible {
                        SidebarView()
                            .frame(width: effectiveSidebarWidth, height: totalHeight)
                            .clipped()
                            .transition(.move(edge: .leading).combined(with: .opacity))

                        // Unified glass resize handle with subtle sidebar seam hairline
                        GlassSplitResizeHandle(
                            axis: .horizontal,
                            hitThickness: 10,
                            crossLength: totalHeight,
                            showHairline: true,
                            accentColor: GitXTheme.accentColor(for: activeAccentIndex),
                            coordinateSpaceName: sidebarSplitSpaceId,
                            onDragChanged: { delta in
                                let base = dragStartWidth ?? effectiveSidebarWidth
                                if dragStartWidth == nil {
                                    dragStartWidth = effectiveSidebarWidth
                                }
                                sidebarWidth = min(
                                    WorkspaceLayoutMetrics.sidebarMaxUserWidth,
                                    max(WorkspaceLayoutMetrics.sidebarMinUserWidth, base + delta)
                                )
                            },
                            onDragEnded: {
                                dragStartWidth = nil
                            },
                            onDoubleClick: {
                                withAnimation(.spring(response: 0.24, dampingFraction: 0.86)) {
                                    sidebarWidth = 272
                                }
                            }
                        )
                        .padding(.horizontal, -5)
                        .zIndex(5)
                    }

                    VStack(spacing: 0) {
                        if showsRepoTabBar {
                            ActiveRepoTabBar()
                        }

                        ZStack {
                            Group {
                                switch session.selectedDestination {
                                case .dashboard:
                                    if store.settings.showGlobalOverview {
                                        GlobalDashboardView(scrollTracker: overviewScroll)
                                    } else {
                                        EmptyWorkspaceWelcomeView(session: session)
                                    }
                                case .globalStats:
                                    if store.settings.showGlobalStats {
                                        StatsDashboardView(mode: .global, scrollTracker: statsScroll)
                                    } else {
                                        EmptyWorkspaceWelcomeView(session: session)
                                    }
                                case let .repository(id):
                                    if let repo = store.repositories.first(where: { $0.id == id }) {
                                        RepositoryWorkspaceView(model: store.workspaceModel(for: repo))
                                            .id(repo.id)
                                    } else if store.settings.showGlobalOverview {
                                        GlobalDashboardView(scrollTracker: overviewScroll)
                                    } else if store.settings.showGlobalStats {
                                        StatsDashboardView(mode: .global, scrollTracker: statsScroll)
                                    } else {
                                        EmptyWorkspaceWelcomeView(session: session)
                                    }
                                case .empty:
                                    EmptyWorkspaceWelcomeView(session: session)
                                }
                            }
                            .frame(minWidth: 0, maxWidth: .infinity, minHeight: 0, maxHeight: .infinity)
                            .padding(.top, (!session.isSidebarVisible && !showsRepoTabBar) ? 28 : 0)

                            if !session.isSidebarVisible {
                                VStack {
                                    HStack(spacing: 8) {
                                        GlassCircleIconButton(
                                            symbol: "sidebar.left",
                                            size: 30,
                                            iconSize: 12.5,
                                            useCardSurface: true,
                                            help: lang.t("展开侧边栏 (⌘\\)", "Show Sidebar (⌘\\)")
                                        ) {
                                            withAnimation(.spring(response: 0.26, dampingFraction: 0.86)) {
                                                session.isSidebarVisible = true
                                            }
                                        }
                                        .padding(.leading, 78)
                                        .padding(.top, showsRepoTabBar ? -39 : 9)

                                        GlassCircleIconButton(
                                            symbol: "gearshape",
                                            size: 30,
                                            iconSize: 12.5,
                                            useCardSurface: true,
                                            help: lang.t("设置 (⌘,)", "Settings (⌘,)")
                                        ) {
                                            openWindow(id: "settings-window")
                                            NSApp.activate(ignoringOtherApps: true)
                                        }
                                        .padding(.top, showsRepoTabBar ? -39 : 9)

                                        if !showsRepoTabBar {
                                            TitlebarDragZoomArea()
                                                .frame(height: 34)
                                                .frame(maxWidth: .infinity)
                                                .padding(.top, 7)
                                        } else {
                                            Spacer()
                                        }
                                    }
                                    Spacer()
                                }
                                .zIndex(10)
                            }

                            // OfferLoop-style floating glass dock only on global overview / stats views
                            if (session.selectedDestination == .dashboard && store.settings.showGlobalOverview)
                                || (session.selectedDestination == .globalStats && store.settings.showGlobalStats) {
                                VStack {
                                    Spacer()
                                    FloatingGlassDock(
                                        selection: $bindableSession.selectedDestination,
                                        scrollTracker: session.selectedDestination == .globalStats ? statsScroll : overviewScroll,
                                        showOverview: store.settings.showGlobalOverview,
                                        showStats: store.settings.showGlobalStats
                                    ) {
                                        store.addLocalRepositoryPanel()
                                    }
                                    .padding(.bottom, 18)
                                }
                            }
                        }
                        .frame(minWidth: 0, maxWidth: .infinity, minHeight: 0, maxHeight: .infinity)
                    }
                    .frame(width: rightPaneWidth, height: totalHeight)
                    .clipped()
                }
                .frame(width: totalWidth, height: totalHeight, alignment: .leading)
                .coordinateSpace(name: sidebarSplitSpaceId)
            }
            .ignoresSafeArea(edges: .top)

            if let drag = store.activeTabDrag,
               drag.hoveredTargetSessionId == session.id,
               drag.sourceSessionId != session.id {
                let draggedName = store.repositories.first(where: { $0.id == drag.repoId })?.name ?? lang.t("仓库", "Repository")
                RoundedRectangle(cornerRadius: 12, style: .continuous)
                    .strokeBorder(Color(hex: 0x3B82F6), lineWidth: 2.5)
                    .padding(3)
                    .overlay(alignment: .top) {
                        HStack(spacing: 6) {
                            Image(systemName: "arrow.down.to.line.compact")
                                .font(.system(size: 11, weight: .bold))
                            Text(lang.t("松手将「\(draggedName)」移入此窗口", "Drop to move \"\(draggedName)\" into this window"))
                                .font(.system(size: 12, weight: .semibold))
                        }
                        .foregroundStyle(.white)
                        .padding(.horizontal, 14)
                        .padding(.vertical, 7)
                        .background(Color(hex: 0x3B82F6), in: Capsule(style: .continuous))
                        .shadow(color: Color(hex: 0x3B82F6).opacity(0.35), radius: 10, x: 0, y: 4)
                        .padding(.top, 52)
                    }
                    .allowsHitTesting(false)
                    .transition(.opacity)
                    .zIndex(25)
            }

            if session.showQuickSwitcher {
                QuickSwitcherOverlay()
                    .transition(.opacity.combined(with: .scale(scale: 0.96)))
                    .zIndex(20)
            }

            if session.isPrimary, let toast = store.toast {
                VStack {
                    ToastOverlay(toast: toast)
                        .padding(.top, 16)
                    Spacer()
                }
                .transition(.move(edge: .top).combined(with: .opacity))
                .allowsHitTesting(false)
                .zIndex(30)
            }
        }
        .background(WindowAccessor(sessionId: session.id, store: store))
        .sheet(isPresented: session.isPrimary ? $bindableStore.showCloneSheet : .constant(false)) {
            CloneRepoSheet()
        }
        .sheet(isPresented: session.isPrimary ? $bindableStore.showScanSheet : .constant(false)) {
            ScanReposSheet()
        }
        .sheet(isPresented: session.isPrimary ? $bindableStore.showSourcetreeImportSheet : .constant(false)) {
            SourcetreeImportSheet()
        }
        .sheet(isPresented: session.isPrimary ? $bindableStore.showNewGroupSheet : .constant(false)) {
            NewGroupSheet()
        }
        .sheet(
            isPresented: session.isPrimary ? $bindableUpdater.showUpdateSheet : .constant(false),
            onDismiss: { store.updater.updateSheetDidDismiss() }
        ) {
            UpdateSheet()
        }
        .task {
            if session.isPrimary {
                await store.bootstrap()
            }
        }
        .onDisappear {
            if !session.isPrimary {
                store.unregisterSecondarySession(session.id)
            }
        }
    }

    private var showsRepoTabBar: Bool {
        WorkspaceLayoutMetrics.shouldShowRepoTabBar(
            settingEnabled: store.settings.showRepoTabBar,
            openTabCount: session.openTabRepoIds.count
        )
    }

    private var activeAccentIndex: Int {
        if case let .repository(id) = session.selectedDestination,
           let repo = store.repositories.first(where: { $0.id == id }) {
            return store.accentIndex(for: repo)
        }
        if session.selectedDestination == .globalStats {
            return 3
        }
        return 2
    }
}

private final class WindowAccessorNSView: NSView {
    var onWindowAttached: ((NSWindow) -> Void)?

    override func viewDidMoveToWindow() {
        super.viewDidMoveToWindow()
        if let window {
            onWindowAttached?(window)
        }
    }
}

private struct WindowAccessor: NSViewRepresentable {
    let sessionId: UUID
    let store: AppStore

    func makeNSView(context: Context) -> WindowAccessorNSView {
        let view = WindowAccessorNSView()
        view.onWindowAttached = { window in
            store.registerWindow(window, for: sessionId)
        }
        DispatchQueue.main.async {
            if let window = view.window {
                store.registerWindow(window, for: sessionId)
            }
        }
        return view
    }

    func updateNSView(_ nsView: WindowAccessorNSView, context: Context) {
        nsView.onWindowAttached = { window in
            store.registerWindow(window, for: sessionId)
        }
        DispatchQueue.main.async {
            if let window = nsView.window {
                store.registerWindow(window, for: sessionId)
            }
        }
    }
}

private struct EmptyWorkspaceWelcomeView: View {
    @Environment(\.interfaceLayout) private var metrics
    let session: WindowSession
    @Environment(AppStore.self) private var store
    @Environment(\.appLanguage) private var lang

    var body: some View {
        let hasRepositories = !store.topLevelRepositories.isEmpty
        VStack(spacing: metrics.section(16)) {
            ZStack {
                RoundedRectangle(cornerRadius: 18, style: .continuous)
                    .fill(GitXTheme.accentGradient(for: 1))
                    .frame(width: 56, height: 56)
                Image(systemName: "arrow.triangle.branch")
                    .font(.system(size: 24, weight: .bold))
                    .foregroundStyle(.white)
            }

            VStack(spacing: metrics.detailGap(6)) {
                Text(hasRepositories
                     ? lang.t("选择一个仓库开始工作", "Select a Repository to Begin")
                     : lang.t("欢迎使用 GitX", "Welcome to GitX"))
                    .font(.system(size: metrics.title(19), weight: .bold, design: .rounded))
                    .foregroundStyle(.primary)

                Text(hasRepositories
                     ? lang.t("从左侧栏打开已添加的仓库，或添加一个新的本地仓库。", "Open an existing repository from the sidebar, or add a new local repository.")
                     : lang.t("添加本地 Git 仓库、从 URL 克隆，或扫描本地文件夹即可开始。", "Add a local Git repository, clone from URL, or scan a folder to get started."))
                    .font(.system(size: metrics.detail(13)))
                    .foregroundStyle(.secondary)
                    .multilineTextAlignment(.center)
                    .frame(maxWidth: 400)
            }

            HStack(spacing: 10) {
                Button {
                    store.addLocalRepositoryPanel()
                } label: {
                    Label(lang.t("添加本地仓库", "Add Local Repo"), systemImage: "folder.badge.plus")
                }
                .buttonStyle(GlassPrimaryButtonStyle(accentIndex: 1, size: .large))

                Button {
                    store.showCloneSheet = true
                } label: {
                    Label(lang.t("克隆仓库", "Clone"), systemImage: "arrow.down.circle")
                }
                .buttonStyle(GlassSecondaryButtonStyle(size: .large))

                Button {
                    store.showScanSheet = true
                } label: {
                    Label(lang.t("扫描文件夹", "Scan Folder"), systemImage: "doc.text.magnifyingglass")
                }
                .buttonStyle(GlassSecondaryButtonStyle(size: .large))
            }

            if !hasRepositories && SourcetreeImporter.canImport() {
                Button {
                    store.showSourcetreeImportSheet = true
                } label: {
                    Label(lang.t("一键导入 Sourcetree 仓库", "Import Sourcetree Repos"), systemImage: "square.and.arrow.down.on.square")
                }
                .buttonStyle(GlassSecondaryButtonStyle(size: .regular))
            } else if hasRepositories && !session.isSidebarVisible {
                Button {
                    withAnimation(.spring(response: 0.26, dampingFraction: 0.86)) {
                        session.isSidebarVisible = true
                    }
                } label: {
                    Label(lang.t("展开侧边栏", "Show Sidebar"), systemImage: "sidebar.left")
                }
                .buttonStyle(GlassSecondaryButtonStyle(size: .regular))
            }

            if hasRepositories {
                Text(lang.t("提示：按 ⌘K 可快速切换仓库", "Tip: Press ⌘K to quickly switch repositories"))
                    .font(.system(size: metrics.detail(11.5)))
                    .foregroundStyle(.tertiary)
                    .padding(.top, 2)
            }
        }
        .frame(maxWidth: 520)
        .glassCard(cornerRadius: 22, padding: 28, shadowStyle: .lightweight())
        .frame(maxWidth: .infinity, maxHeight: .infinity)
        .padding(24)
    }
}
