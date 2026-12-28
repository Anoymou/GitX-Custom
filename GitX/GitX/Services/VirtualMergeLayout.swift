import Foundation

/// A second drawing layer. It never adds a parent to a Git commit or a lane to its real graph.
struct VirtualMergeLayout: Sendable {
    struct Segment: Sendable {
        enum Part { case top, middle, bottom }
        let part: Part
        let lane: Int
        let merge: BranchMerge
    }
    var segments: [String: [Segment]] = [:]
    var badges: [String: BranchMerge] = [:]
    var laneCount = 0

    init(rows: [CommitGraphRow] = [], merges: [BranchMerge] = [], showLines: Bool = true) {
        guard !merges.isEmpty, !rows.isEmpty else { return }
        var positions = [String: Int]()
        for (index, row) in rows.enumerated() { positions[row.id] = index }
        var intervals = [(Int, Int, BranchMerge)]()
        for info in merges where info.state != .unverified {
            guard let pr = info.record else { continue }
            badges[pr.result] = info
            guard showLines, info.virtual, let a = positions[pr.result], let b = positions[pr.head], a != b else { continue }
            intervals.append((min(a,b), max(a,b), info))
        }
        // History may be date- or topology-ordered. Route overlapping links on separate rails.
        var ends: [Int: Int] = [:]
        for (lo, hi, info) in intervals.sorted(by: { $0.0 < $1.0 }) {
            // Keep short links close to their endpoints even when distant history is very wide.
            var lane = rows[lo...hi].map(\.maxLaneCount).max() ?? 1
            while let end = ends[lane], end >= lo { lane += 1 }
            ends[lane] = hi
            laneCount = max(laneCount, lane + 1)
            for i in lo...hi {
                segments[rows[i].id, default: []].append(Segment(
                    part: i == lo ? .top : i == hi ? .bottom : .middle, lane: lane, merge: info
                ))
            }
        }
    }
}
