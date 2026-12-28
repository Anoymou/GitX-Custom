import SwiftUI

struct HistoryGraphCell: View {
    let model: RepositoryWorkspaceModel
    let row: CommitGraphRow
    let spacing: CGFloat
    @Environment(\.colorScheme) private var scheme

    var body: some View {
        let segments = model.mergeInsights.layout.segments[row.id] ?? []
        ZStack(alignment: .leading) {
            // Graph Canvas
            Canvas { context, size in
                let midY = size.height / 2
                func xFor(_ lane: Int) -> CGFloat {
                    10 + CGFloat(lane) * spacing
                }

                // Pass-through vertical lines
                for edge in row.passThroughEdges {
                    let x = xFor(edge.fromLane)
                    var path = Path()
                    path.move(to: CGPoint(x: x, y: 0))
                    path.addLine(to: CGPoint(x: x, y: size.height))
                    context.stroke(path, with: .color(GitXTheme.graphLaneColor(edge.colorIndex)), lineWidth: 2)
                }

                // Incoming curves (top -> node)
                for edge in row.incomingEdges {
                    let fromX = xFor(edge.fromLane)
                    let toX = xFor(edge.toLane)
                    var path = Path()
                    path.move(to: CGPoint(x: fromX, y: 0))
                    if edge.fromLane == edge.toLane {
                        path.addLine(to: CGPoint(x: toX, y: midY))
                    } else {
                        path.addCurve(
                            to: CGPoint(x: toX, y: midY),
                            control1: CGPoint(x: fromX, y: midY * 0.55),
                            control2: CGPoint(x: toX, y: midY * 0.45)
                        )
                    }
                    context.stroke(path, with: .color(GitXTheme.graphLaneColor(edge.colorIndex)), lineWidth: 2)
                }

                // Outgoing curves (node -> bottom)
                for edge in row.outgoingEdges {
                    let fromX = xFor(edge.fromLane)
                    let toX = xFor(edge.toLane)
                    var path = Path()
                    path.move(to: CGPoint(x: fromX, y: midY))
                    if edge.fromLane == edge.toLane {
                        path.addLine(to: CGPoint(x: toX, y: size.height))
                    } else {
                        path.addCurve(
                            to: CGPoint(x: toX, y: size.height),
                            control1: CGPoint(x: fromX, y: midY + (size.height - midY) * 0.45),
                            control2: CGPoint(x: toX, y: midY + (size.height - midY) * 0.55)
                        )
                    }
                    context.stroke(path, with: .color(GitXTheme.graphLaneColor(edge.colorIndex)), lineWidth: 2)
                }

                // The dashed rail is independent of incoming and outgoing Git edges.
                for segment in segments {
                    let rail = xFor(segment.lane)
                    let node = xFor(row.lane)
                    var path = Path()
                    switch segment.part {
                    case .top:
                        path.move(to: CGPoint(x: node, y: midY))
                        path.addCurve(to: CGPoint(x: rail, y: size.height),
                                      control1: CGPoint(x: rail, y: midY),
                                      control2: CGPoint(x: rail, y: midY + 3))
                    case .bottom:
                        path.move(to: CGPoint(x: rail, y: 0))
                        path.addCurve(to: CGPoint(x: node, y: midY),
                                      control1: CGPoint(x: rail, y: midY - 3),
                                      control2: CGPoint(x: rail, y: midY))
                    case .middle:
                        path.move(to: CGPoint(x: rail, y: 0))
                        path.addLine(to: CGPoint(x: rail, y: size.height))
                    }
                    context.stroke(path, with: .color(scheme == .dark ? .cyan : Color(hex: 0x087F86)),
                                   style: StrokeStyle(lineWidth: 1.8, lineCap: .round, dash: [3, 4]))
                }

                // Commit Node Dot
                let cx = xFor(row.lane)
                let dotRadius: CGFloat = row.commit.refs.isEmpty ? 3.6 : 4.8
                let dotRect = CGRect(x: cx - dotRadius, y: midY - dotRadius, width: dotRadius * 2, height: dotRadius * 2)
                context.fill(Path(ellipseIn: dotRect), with: .color(GitXTheme.graphLaneColor(row.colorIndex)))
                if !row.commit.refs.isEmpty || row.commit.isMerge {
                    context.stroke(Path(ellipseIn: dotRect), with: .color(scheme == .dark ? Color(hex: 0x181B24) : .white), lineWidth: 1.5)
                }
            }
            ForEach(segments, id: \.lane) { segment in
                MergeBadge(model: model, info: segment.merge, style: .rail)
                    .offset(x: 4 + CGFloat(segment.lane) * spacing)
            }
        }
    }
}
