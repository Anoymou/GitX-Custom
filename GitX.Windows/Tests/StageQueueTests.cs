using GitX.Client;

internal static class StageQueueTests
{
    public static void Run(Action<bool, string> check)
    {
        var queue = new StageQueue();
        var a = new Change("a", null, 'M', false);
        var b = new Change("b", null, 'M', true, "100644:before");
        var stagedA = a with { Staged = true, IndexEntry = "100644:after" };
        var unstagedB = b with { Staged = false, IndexEntry = null };
        queue.Set(a, true);
        queue.Set(a, false);
        check(queue.TakeBatch([a]).Length == 0, "a check immediately undone needs no Git write");

        queue.Set(a, true);
        queue.Set(b, false);
        var batch = queue.TakeBatch([a, b]);
        check(batch.Length == 2 && batch.Contains(a) && batch.Contains(b)
            && queue.IsChecked(a) && !queue.IsChecked(b), "mixed requests stay visible during the write");
        queue.Set(a, false);
        queue.Set(b, true);
        var c = new Change("c", null, '?', false);
        queue.Set(c, true);
        queue.Complete(batch, [stagedA, unstagedB, c]);
        var next = queue.TakeBatch([stagedA, unstagedB, c]);
        check(next.Length == 3 && next.Contains(stagedA) && next.Contains(unstagedB) && next.Contains(c)
            && !queue.IsChecked(stagedA) && queue.IsChecked(unstagedB),
            "in-flight reversals use the new index identity and keep later files");
        queue.Complete(next, [stagedA, unstagedB, c]);
        check(queue.TakeBatch([stagedA, unstagedB, c]).Length == 0 && queue.IsChecked(stagedA) && !queue.IsChecked(unstagedB)
            && !queue.IsChecked(c), "a failed write rolls back to Git status without retrying");

        queue.Set(a, true);
        batch = queue.TakeBatch([a]);
        queue.Set(a, false);
        queue.Set(a, true);
        queue.Complete(batch, [stagedA]);
        check(queue.TakeBatch([stagedA]).Length == 0, "only the final checkbox intent matters");

        queue.Set(a, true);
        batch = queue.TakeBatch([a]);
        queue.Set(a, false);
        queue.Complete(batch, [a with { Code = 'U' }]);
        check(queue.TakeBatch([]).Length == 0, "a conflict cannot turn a reversal into a new write");

        queue.Set(a, true);
        batch = queue.TakeBatch([a]);
        queue.Set(a, false);
        queue.Complete(batch, [stagedA, a]);
        check(queue.TakeBatch([stagedA, a]).Length == 0, "a failed check and reversal keep a pre-existing partial stage");

        queue.Set(stagedA, false);
        queue.Set(a, true);
        queue.Set(a, false);
        batch = queue.TakeBatch([stagedA, a]);
        check(batch.SequenceEqual([stagedA]) && !queue.IsChecked(stagedA) && !queue.IsChecked(a),
            "clicks on the other half of a partial file cannot replace an earlier request");
        queue.Complete(batch, [stagedA, a]);
        check(queue.IsChecked(stagedA) && !queue.IsChecked(a) && queue.TakeBatch([stagedA, a]).Length == 0,
            "failed unstage restores both halves of a partial file");

        queue.Set(a, true);
        check(queue.CanToggle(a) && !queue.CanToggle(stagedA),
            "only the requested half can be cancelled before dispatch");
        queue.Set(a, false);
        check(queue.CanToggle(a) && queue.CanToggle(stagedA) && !queue.IsPending(a.Path)
            && queue.TakeBatch([stagedA, a]).Length == 0,
            "cancel before dispatch releases both halves without an index write");

        foreach (var first in new[] { stagedA, a })
        {
            var other = first.Staged ? a : stagedA;
            queue.Set(first, !first.Staged);
            batch = queue.TakeBatch([stagedA, a, b]);
            check(!queue.CanToggle(first) && !queue.CanToggle(other) && queue.CanToggle(b),
                "only the partial path is locked during its write");
            queue.Set(first, first.Staged);
            queue.Set(other, !other.Staged);
            queue.Set(b, false);
            queue.Complete(batch, [other, b]);
            var remaining = queue.TakeBatch([other, b]);
            check(remaining.SequenceEqual([b]) && !queue.IsPending(first.Path),
                "no inverse Git operation may replace the partial index after a successful write");
            queue.Complete(remaining, [other, unstagedB]);
        }

        queue.Set(b, false);
        batch = queue.TakeBatch([b]);
        queue.Set(b, true);
        queue.Complete(batch, [unstagedB, b with { IndexEntry = "100644:external" }]);
        check(!queue.IsPending(b.Path), "an external partial stage blocks an automatic reverse write");
    }
}
