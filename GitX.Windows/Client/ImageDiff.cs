using System.Globalization;

namespace GitX.Client;

public abstract record ImageRevisionRef
{
    public sealed record WorkingTree : ImageRevisionRef;
    public sealed record Index : ImageRevisionRef;
    public sealed record Revision(string Ref) : ImageRevisionRef;
    public sealed record MergeBase(string BaseRef, string TargetRef) : ImageRevisionRef;
}

public sealed record ImageDiffSource(
    string? OldPath,
    string NewPath,
    ImageRevisionRef? OldRef,
    ImageRevisionRef? NewRef)
{
    public string EffectiveOldPath => string.IsNullOrEmpty(OldPath) ? NewPath : OldPath;

    public static ImageDiffSource? ForChange(Change change)
    {
        if (!ImageDiff.IsSupportedImagePath(change.Path)
            && (change.Original == null || !ImageDiff.IsSupportedImagePath(change.Original)))
            return null;

        if (change.Staged)
        {
            ImageRevisionRef? oldRef = change.Code == 'A' ? null : new ImageRevisionRef.Revision("HEAD");
            ImageRevisionRef? newRef = change.Code == 'D' ? null : new ImageRevisionRef.Index();
            return new(change.Original, change.Path, oldRef, newRef);
        }

        if (change.Code == '?')
            return new(null, change.Path, null, new ImageRevisionRef.WorkingTree());

        ImageRevisionRef? workOld = new ImageRevisionRef.Index();
        ImageRevisionRef? workNew = change.Code == 'D' ? null : new ImageRevisionRef.WorkingTree();
        return new(change.Original, change.Path, workOld, workNew);
    }

    public static ImageDiffSource? ForCommitFile(string commitHash, string filePath, string? oldPath = null, string? status = null)
    {
        var candidate = status?.StartsWith('D') == true ? (oldPath ?? filePath) : filePath;
        if (!ImageDiff.IsSupportedImagePath(candidate)
            && (oldPath == null || !ImageDiff.IsSupportedImagePath(oldPath)))
            return null;

        var ch = status?.Length > 0 ? char.ToUpperInvariant(status[0]) : 'M';
        ImageRevisionRef? oldRef = ch == 'A' ? null : new ImageRevisionRef.Revision(commitHash + "^");
        ImageRevisionRef? newRef = ch == 'D' ? null : new ImageRevisionRef.Revision(commitHash);
        return new(oldPath, filePath, oldRef, newRef);
    }
}

public sealed record ImageSideData(byte[]? Bytes, long ByteSize, bool TooLarge, bool Absent)
{
    public bool HasBytes => Bytes is { Length: > 0 } && !TooLarge && !Absent;
}

public sealed record ImageDiffData(ImageSideData Old, ImageSideData New)
{
    public bool HasBoth => Old.HasBytes && New.HasBytes;
    public bool HasAny => Old.HasBytes || New.HasBytes;
    public bool IsTooLarge => Old.TooLarge || New.TooLarge;
    public long LargestTooLargeBytes => Math.Max(Old.TooLarge ? Old.ByteSize : 0, New.TooLarge ? New.ByteSize : 0);
}

public static class ImageDiff
{
    public const long DefaultMaxAutoBytes = 20L * 1024 * 1024;
    public const int DefaultMaxDecodePixels = 2000;

    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".heic", ".heif", ".bmp", ".ico", ".tiff", ".tif"
    };

    public static bool IsSupportedImagePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var ext = Path.GetExtension(path);
        return ext.Length > 0 && SupportedExtensions.Contains(ext);
    }
}

public sealed partial class Repository
{
    public async Task<ImageDiffData> LoadImageDiffAsync(
        ImageDiffSource source,
        long maxAutoBytes = ImageDiff.DefaultMaxAutoBytes,
        bool forceLoad = false,
        CancellationToken token = default)
    {
        var oldTask = LoadImageSideAsync(source.EffectiveOldPath, source.OldRef, maxAutoBytes, forceLoad, token);
        var newTask = LoadImageSideAsync(source.NewPath, source.NewRef, maxAutoBytes, forceLoad, token);
        await Task.WhenAll(oldTask, newTask).ConfigureAwait(false);
        return new(oldTask.Result, newTask.Result);
    }

    public async Task<ImageSideData> LoadImageSideAsync(
        string filePath,
        ImageRevisionRef? reference,
        long maxAutoBytes = ImageDiff.DefaultMaxAutoBytes,
        bool forceLoad = false,
        CancellationToken token = default)
    {
        if (reference == null || string.IsNullOrWhiteSpace(filePath))
            return new(null, 0, false, true);

        switch (reference)
        {
            case ImageRevisionRef.WorkingTree:
            {
                var fullPath = Path.Combine(Root, filePath);
                var info = new FileInfo(fullPath);
                if (!info.Exists) return new(null, 0, false, true);
                if (!forceLoad && info.Length > maxAutoBytes)
                    return new(null, info.Length, true, false);
                var bytes = await File.ReadAllBytesAsync(fullPath, token).ConfigureAwait(false);
                return new(bytes, bytes.Length, false, false);
            }

            case ImageRevisionRef.Index:
                return await LoadGitImageObjectAsync($":{filePath}", maxAutoBytes, forceLoad, token).ConfigureAwait(false);

            case ImageRevisionRef.Revision rev:
                ValidateRevision(rev.Ref);
                return await LoadGitImageObjectAsync($"{rev.Ref}:{filePath}", maxAutoBytes, forceLoad, token).ConfigureAwait(false);

            case ImageRevisionRef.MergeBase mb:
            {
                ValidateRevision(mb.BaseRef);
                ValidateRevision(mb.TargetRef);
                string resolved = mb.BaseRef;
                try
                {
                    var res = await Git(["merge-base", mb.BaseRef, mb.TargetRef], token).ConfigureAwait(false);
                    var trimmed = res.Trim();
                    if (trimmed.Length > 0) resolved = trimmed;
                }
                catch (IOException) { }
                return await LoadGitImageObjectAsync($"{resolved}:{filePath}", maxAutoBytes, forceLoad, token).ConfigureAwait(false);
            }

            default:
                return new(null, 0, false, true);
        }
    }

    private async Task<ImageSideData> LoadGitImageObjectAsync(
        string objectSpec,
        long maxAutoBytes,
        bool forceLoad,
        CancellationToken token)
    {
        long byteSize;
        try
        {
            var sizeRaw = (await Git(["cat-file", "-s", objectSpec], token).ConfigureAwait(false)).Trim();
            if (!long.TryParse(sizeRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out byteSize) || byteSize < 0)
                return new(null, 0, false, true);
        }
        catch (IOException)
        {
            return new(null, 0, false, true);
        }

        if (!forceLoad && byteSize > maxAutoBytes)
            return new(null, byteSize, true, false);

        try
        {
            var (data, _) = await Commands.RunBytes(git, Root,
                ["--no-pager", "-c", "core.quotePath=false", "show", objectSpec], token).ConfigureAwait(false);
            return new(data, data.Length, false, false);
        }
        catch (IOException)
        {
            return new(null, 0, false, true);
        }
    }
}
