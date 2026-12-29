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
        var external = stagedA with { IndexEntry = "100644:external" };
        queue.Set(a, true);
        var rejected = queue.TakeBatch([a]);
        queue.Set(a, false);
        queue.Complete(rejected, [external]);
        check(!queue.IsPending(a.Path) && queue.IsChecked(external),
            "a rejected add must not undo another client's staged content");

        var rename = new Change("new.txt", "old.txt", 'R', true, "100644:renamed");
        queue.Set(rename, false);
        var renaming = queue.TakeBatch([rename, a]);
        check(!queue.CanToggle(rename) && queue.CanToggle(a),
            "a dispatched rename cannot be reversed while other paths remain available");
        queue.Set(rename, true);
        queue.Complete(renaming, [new("old.txt", null, 'D', false), new("new.txt", null, '?', false)]);
        check(!queue.IsPending(rename.Path) && queue.CanToggle(rename),
            "unstaging a rename cannot enqueue just the new path");
        queue.Set(rename, false);
        renaming = queue.TakeBatch([rename]);
        check(queue.Complete(renaming, [new("old.txt", null, 'M', true, "100644:external"), new("new.txt", null, '?', false)]) == rename.Path,
            "restaging the original path of a rename invalidates the waiting batch");
        queue.Set(stagedA, false);
        var restoring = queue.TakeBatch([stagedA]);
        queue.Set(stagedA, true);
        check(queue.Complete(restoring, [rename with { Original = stagedA.Path }]) == stagedA.Path,
            "an external rename still counts as staging the old path after a second click");

        var plain = Snapshot.Parse("1 .M N... 100644 100644 100644 base base a\0").Changes.Single();
        var split = Snapshot.Parse("1 MM N... 100644 100644 100644 base staged a\0").Changes;
        var working = split.Single(c => !c.Staged);
        check(plain != working && working.IndexEntry == split.Single(c => c.Staged).IndexEntry,
            "changing the index invalidates an unstaged row and its diff even when the path and code stay the same");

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
        check(next.SequenceEqual([c]) && queue.IsChecked(stagedA) && !queue.IsChecked(unstagedB),
            "failed and skipped writes cannot reverse external changes, later files stay queued");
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

    public static async Task RunWrites(Repository repo, Func<string[], Task> git, Action<bool, string> check)
    {
        const string path = "feature.txt";
        const string added = "queue added.txt";
        string file = Path.Combine(repo.Root, path);
        string addedFile = Path.Combine(repo.Root, added);
        var queue = new StageQueue();
        async Task<List<Change>> Rows() => (await repo.Status(default)).Changes;
        Change[] BeginReversal(List<Change> changes)
        {
            foreach (var change in changes) queue.Set(change, !change.Staged);
            var pending = queue.TakeBatch(changes);
            foreach (var change in changes) queue.Set(change, change.Staged);
            return pending;
        }

        async Task<bool> Rejected(Change[] changes)
        {
            try { await queue.WriteBatch(repo, changes, default); }
            catch (InvalidOperationException) { return true; }
            return false;
        }

        await File.WriteAllTextAsync(file, "local\n");
        await File.WriteAllTextAsync(addedFile, "added\n");
        await git(["add", "--", added]);
        var rows = await Rows();
        var batch = BeginReversal(rows);
        await queue.WriteBatch(repo, batch, default);
        var written = await Rows();
        queue.Complete(batch, written);
        var inverse = queue.TakeBatch(written);
        check(inverse.Length == 2 && inverse.All(written.Contains),
            "successful mixed writes can reverse using only the verified index entries");
        await queue.WriteBatch(repo, inverse, default);
        var restored = await Rows();
        queue.Complete(inverse, restored);
        check(restored.SequenceEqual(rows), "ordinary rapid reversals restore both original index entries");
        await git(["restore", "--staged", "--", added]);
        File.Delete(addedFile);

        foreach (bool partial in new[] { false, true })
        {
            batch = BeginReversal(await Rows());
            await File.WriteAllTextAsync(file, "external\n");
            await git(["add", "--", path]);
            if (partial) await File.AppendAllTextAsync(file, "worktree\n");
            var external = await Rows();
            bool rejected = await Rejected(batch);
            var actual = await Rows();
            queue.Complete(batch, actual);
            check(rejected && actual.SequenceEqual(external) && !queue.IsPending(path),
                $"a concurrent git add survives a rejected toggle (partial={partial})");
            await git(["restore", "--staged", "--", path]);
            if (partial)
            {
                var before = external.Single(c => !c.Staged);
                var after = (await Rows()).Single();
                check(before != after && (await repo.Preview(after, default)).Any(l => l.Text == "external"),
                    "unstaging the other half invalidates the selected working diff");
            }
        }

        batch = BeginReversal(await Rows());
        await queue.WriteBatch(repo, batch, default);
        await File.WriteAllTextAsync(file, "new external version\n");
        await git(["add", "--", path]);
        rows = await Rows();
        var skipped = queue.Complete(batch, rows);
        check(skipped == path && !queue.IsPending(path) && rows.Single().Staged,
            "a replacement made before readback is reported and stays staged");

        batch = BeginReversal(rows);
        await queue.WriteBatch(repo, batch, default);
        rows = await Rows();
        queue.Complete(batch, rows);
        inverse = queue.TakeBatch(rows);
        await File.AppendAllTextAsync(file, "newer worktree edit\n");
        check(inverse.Length == 1 && await Rejected(inverse) && !(await Rows()).Single().Staged,
            "an automatic restage cannot include newer worktree edits");
        queue.Complete(inverse, await Rows());
        await git(["restore", "--", path]);

        File.Delete(file);
        batch = BeginReversal(await Rows());
        await queue.WriteBatch(repo, batch, default);
        rows = await Rows();
        queue.Complete(batch, rows);
        inverse = queue.TakeBatch(rows);
        check(inverse is [{ Staged: true, Code: 'D' }], "an ordinary deletion can still be reversed");
        await File.WriteAllTextAsync(file, "replacement after readback\n");
        await git(["add", "--", path]);
        check(await Rejected(inverse) && (await Rows()).Single() is { Staged: true, Code: 'M' },
            "an external edit after readback is revalidated before the inverse write");
        queue.Complete(inverse, await Rows());
        await git(["restore", "--staged", "--worktree", "--", path]);

        await git(["mv", "--", path, added]);
        rows = await Rows();
        var rename = rows.Single();
        batch = BeginReversal(rows);
        await queue.WriteBatch(repo, batch, default);
        rows = await Rows();
        queue.Complete(batch, rows);
        check(rename.Code == 'R' && rows.All(c => !c.Staged)
            && rows.Any(c => c.Path == path && c.Code == 'D') && rows.Any(c => c.Path == added && c.Code == '?')
            && queue.TakeBatch(rows).Length == 0, "unstaging a rename never re-adds the new path on its own");
        await repo.StageBatch(rows, true, requireCurrent: true);
        check((await Rows()).Single() == rename, "stage all after a queued restore includes both sides of the rename");
        await git(["restore", "--staged", "--", path, added]);
        File.Move(addedFile, file);

        // The previous render has one row in each section. Both rows belong to the
        // opposite batch by the time the checkbox write has finished.
        await File.WriteAllTextAsync(file, "bulk\n");
        await File.WriteAllTextAsync(addedFile, "added\n");
        await git(["add", "--", path]);
        foreach (bool stageAll in new[] { true, false })
        {
            if (!stageAll)
            {
                await git(["restore", "--staged", "--", added]);
                await git(["add", "-N", "--", added]);
            }
            rows = await Rows();
            queue.Set(rows.Single(c => c.Staged == stageAll), !stageAll);
            batch = queue.TakeBatch(rows);
            await queue.WriteBatch(repo, batch, default);
            var live = await Rows();
            check(queue.Complete(batch, live) == null && live.Count == 2 && live.All(c => c.Staged != stageAll),
                $"the checkbox readback supplies both bulk targets (stage={stageAll})");
            await repo.StageBatch(live, stageAll, requireCurrent: true);
            var result = await Rows();
            check(result.Count == 2 && result.All(c => c.Staged == stageAll),
                $"bulk write after a queued toggle includes the toggled file (stage={stageAll})");
        }
        File.Delete(addedFile);

        foreach (bool partial in new[] { false, true })
        {
            await File.WriteAllTextAsync(file, "local\n");
            if (partial)
            {
                await git(["add", "--", path]);
                await File.AppendAllTextAsync(file, "extra\n");
            }
            rows = await Rows();
            queue.Set(rows.Single(c => !c.Staged), true);
            batch = queue.TakeBatch(rows);
            await queue.WriteBatch(repo, batch, default);
            await File.WriteAllTextAsync(file, "external\n");
            await git(["add", "--", path]);
            var replaced = await Rows();
            check(queue.Complete(batch, replaced) == path && !queue.IsPending(path),
                $"a replaced checkbox write blocks a waiting unstage all (partial={partial})");

            queue.Set(replaced.Single(), false);
            batch = queue.TakeBatch(replaced);
            await queue.WriteBatch(repo, batch, default);
            await git(["add", "--", path]);
            check(queue.Complete(batch, await Rows()) == path,
                "an external restage during a queued restore blocks the waiting batch");
            await git(["restore", "--staged", "--worktree", "--", path]);
        }
    }
}
