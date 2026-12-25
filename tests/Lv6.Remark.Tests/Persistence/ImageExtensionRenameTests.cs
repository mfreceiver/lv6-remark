using System.Security.Cryptography;
using Lv6.Remark.Localization;
using Lv6.Remark.Presentation.Services;
using Lv6.Remark.Presentation.Views;
using Xunit;

namespace Lv6.Remark.Tests.Persistence;

/// <summary>覆盖扩展名不符时的更名建议、安全更名与对话框文案组装（D165）。</summary>
public sealed class ImageExtensionRenameTests : IDisposable
{
    private static readonly byte[] Png = Convert.FromHexString("89504E470D0A1A0A0000000D4948445200000020");

    private readonly string _folder = Path.Combine(Path.GetTempPath(), $"lv6-rename-{Guid.NewGuid():N}");

    public ImageExtensionRenameTests() => Directory.CreateDirectory(_folder);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void SuggestTargetPathSwapsTheExtensionInTheSameDirectory()
    {
        string source = Create("photo.tif");

        string? target = ImageExtensionRenameHelper.SuggestTargetPath(source, ".png", out bool conflicted);

        Assert.False(conflicted);
        Assert.Equal(Path.Combine(_folder, "photo.png"), target);
    }

    [Fact]
    public void SuggestTargetPathSkipsExistingFilesAndDirectoriesWithNumberedNames()
    {
        string source = Create("photo.tif");
        Create("photo.png");
        Directory.CreateDirectory(Path.Combine(_folder, "photo (2).png"));
        Create("photo (3).png");

        string? target = ImageExtensionRenameHelper.SuggestTargetPath(source, ".png", out bool conflicted);

        Assert.True(conflicted);
        Assert.Equal(Path.Combine(_folder, "photo (4).png"), target);
    }

    [Fact]
    public void SuggestTargetPathGivesUpWhenEveryNumberedNameIsTaken()
    {
        string source = Create("photo.tif");
        Create("photo.png");
        for (int n = 2; n <= 9999; n++)
            Create($"photo ({n}).png");

        string? target = ImageExtensionRenameHelper.SuggestTargetPath(source, ".png", out bool conflicted);

        Assert.Null(target);
        Assert.True(conflicted);
    }

    [Fact]
    public void TryRenameRefusesOnNonWindowsPlatformsWithoutTouchingTheFile()
    {
        if (OperatingSystem.IsWindows())
            return;

        string source = Create("photo.tif");
        string target = Path.Combine(_folder, "photo.png");

        var result = Assert.IsType<ExtensionRenameResult.Failed>(
            ImageExtensionRenameHelper.TryRename(Mismatch(source), target));

        Assert.Equal(Strings.Import_RenameUnsupportedPlatform, result.Message);
        Assert.Equal(Png, File.ReadAllBytes(source));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void MatchesExpectedVersionRequiresCompleteMatchingIdentity()
    {
        string source = Create("photo.tif");
        var stamp = new FileStamp(Png.Length, File.GetLastWriteTimeUtc(source));
        var id = FileObjectId.Read(source);
        Assert.NotNull(id);

        Assert.True(ImageExtensionRenameHelper.MatchesExpectedVersion(stamp, id, stamp, id));
        Assert.False(ImageExtensionRenameHelper.MatchesExpectedVersion(stamp, id, stamp, null));
        Assert.False(ImageExtensionRenameHelper.MatchesExpectedVersion(stamp, null, stamp, id));
        Assert.False(ImageExtensionRenameHelper.MatchesExpectedVersion(stamp, id, new FileStamp(stamp.Length, default), id));
        Assert.False(ImageExtensionRenameHelper.MatchesExpectedVersion(
            new FileStamp(stamp.Length + 1, stamp.LastWriteTimeUtc), id, stamp, id));
        Assert.False(ImageExtensionRenameHelper.MatchesExpectedVersion(
            stamp, new FileObjectId(id!.Value.Volume, id.Value.Low + 1, id.Value.High), stamp, id));
    }

    [Fact]
    public void IsProtectedTargetMatchesPathsAndObjectIds()
    {
        string source = Create("photo.tif");
        var id = FileObjectId.Read(source)!.Value;
        string other = Create("other.tif");

        Assert.True(ImageExtensionRenameHelper.IsProtectedTarget(source, id, [source], []));
        Assert.True(ImageExtensionRenameHelper.IsProtectedTarget(other, id, [], [id]));
        Assert.False(ImageExtensionRenameHelper.IsProtectedTarget(other, FileObjectId.Read(other), [source], []));
    }

    [Fact]
    public void TryRenameReturnsInUseWhenThePathIsProtected()
    {
        string source = Create("photo.tif");
        string target = Path.Combine(_folder, "photo.png");

        var result = Assert.IsType<ExtensionRenameResult.InUse>(
            ImageExtensionRenameHelper.TryRename(Mismatch(source), target, (_, _) => true));

        Assert.Equal(source, result.Path);
        Assert.Equal(Png, File.ReadAllBytes(source));
        Assert.False(File.Exists(target));
    }

    [Theory]
    [InlineData("other-dir/photo.png")]
    [InlineData("photo.bmp")]
    [InlineData("photo")]
    public void TryRenameRejectsTargetsOutsideTheSuggestion(string relativeTarget)
    {
        string source = Create("photo.tif");
        Directory.CreateDirectory(Path.Combine(_folder, "other-dir"));
        string target = Path.GetFullPath(Path.Combine(_folder, relativeTarget));

        var result = Assert.IsType<ExtensionRenameResult.Failed>(
            ImageExtensionRenameHelper.TryRename(Mismatch(source), target));

        Assert.Equal(Strings.Import_RenameInvalidTarget, result.Message);
        Assert.Equal(Png, File.ReadAllBytes(source));
    }

    [Fact]
    public void TryRenameRefusesMissingFileIdentity()
    {
        string source = Create("photo.tif");
        var stamp = new FileStamp(Png.Length, File.GetLastWriteTimeUtc(source));
        var noId = new ExtensionMismatchException(source, ".tif", "PNG", ".png", stamp, sourceFileId: null);
        var noTime = new ExtensionMismatchException(source, ".tif", "PNG", ".png",
            new FileStamp(Png.Length, default), FileObjectId.Read(source));
        var noDir = new ExtensionMismatchException(source, ".tif", "PNG", ".png", stamp, FileObjectId.Read(source),
            sourceDirectoryId: null);
        string target = Path.Combine(_folder, "photo.png");

        var idResult = Assert.IsType<ExtensionRenameResult.Failed>(ImageExtensionRenameHelper.TryRename(noId, target));
        var timeResult = Assert.IsType<ExtensionRenameResult.Failed>(ImageExtensionRenameHelper.TryRename(noTime, target));
        var dirResult = Assert.IsType<ExtensionRenameResult.Failed>(ImageExtensionRenameHelper.TryRename(noDir, target));

        Assert.Equal(Strings.Import_RenameIdentityUnknown, idResult.Message);
        Assert.Equal(Strings.Import_RenameIdentityUnknown, timeResult.Message);
        Assert.Equal(Strings.Import_RenameIdentityUnknown, dirResult.Message);
        Assert.True(File.Exists(source));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public void TryRenameMovesOrRefusesAccordingToPlatformHandleSupport()
    {
        string source = Create("photo.tif");
        string target = Path.Combine(_folder, "photo.png");

        if (!OperatingSystem.IsWindows())
        {
            var unsupported = Assert.IsType<ExtensionRenameResult.Failed>(
                ImageExtensionRenameHelper.TryRename(Mismatch(source), target));
            Assert.Equal(Strings.Import_RenameUnsupportedPlatform, unsupported.Message);
            Assert.True(File.Exists(source));
            return;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Png));
        FileObjectId? id = FileObjectId.Read(source);
        var result = Assert.IsType<ExtensionRenameResult.Succeeded>(
            ImageExtensionRenameHelper.TryRename(Mismatch(source), target));
        Assert.Equal(target, result.NewPath);
        Assert.False(File.Exists(source));
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(target))));
        Assert.Equal(id, FileObjectId.Read(target));
    }

    [Fact]
    public void TryRenameNeverOverwritesAnExistingTargetOnWindows()
    {
        if (!OperatingSystem.IsWindows())
            return;

        string source = Create("photo.tif");
        byte[] existing = [9, 9, 9];
        string target = Create("photo.png", existing);

        var result = Assert.IsType<ExtensionRenameResult.TargetExists>(
            ImageExtensionRenameHelper.TryRename(Mismatch(source), target));

        Assert.Equal(target, result.TargetPath);
        Assert.Equal(existing, File.ReadAllBytes(target));
        Assert.Equal(Png, File.ReadAllBytes(source));
    }

    [Fact]
    public void MismatchExceptionDescribesTheDetectedFormatAndTheSuggestedName()
    {
        var mismatch = new ExtensionMismatchException(
            Path.Combine(_folder, "photo.JPG"), ".jpg", "PNG", ".png", new FileStamp(30, default), null);

        Assert.IsType<NotSupportedException>(mismatch, exactMatch: false);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.ExtensionMismatch, "photo.JPG", "PNG", ".jpg", "photo.png"), mismatch.Message);
        Assert.Equal("photo.png", mismatch.SuggestedNewName);
        Assert.False(mismatch.ClaimedFtif);
        Assert.True(new ExtensionMismatchException("a.ftif", ".ftif", "TIF", ".tif", default, null).ClaimedFtif);
    }

    [Fact]
    public void BuildRenamePromptExplainsTheRenameAndOffersToOpen()
    {
        string source = Create("photo.tif");

        var prompt = EditorSaveDialogs.BuildRenamePrompt(Mismatch(source), forReplaceSource: false);

        Assert.NotNull(prompt);
        Assert.Equal(Path.Combine(_folder, "photo.png"), prompt!.TargetPath);
        Assert.Equal(Strings.Import_RenameTitle, prompt.Title);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenamePrompt, "photo.tif", ".tif", "PNG", "photo.png"), prompt.Message);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenameAndOpen, "photo.png"), prompt.PrimaryLabel);
    }

    [Fact]
    public void BuildRenamePromptUsesNumberedNameAndUseWordingWhenTheTargetIsTaken()
    {
        string source = Create("scan.jpg");
        Create("scan.png");

        var prompt = EditorSaveDialogs.BuildRenamePrompt(Mismatch(source, ".jpg"), forReplaceSource: true);

        Assert.NotNull(prompt);
        Assert.Equal(Path.Combine(_folder, "scan (2).png"), prompt!.TargetPath);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenamePromptConflicted, "scan.jpg", ".jpg", "PNG", "scan (2).png"), prompt.Message);
        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenameAndUse, "scan (2).png"), prompt.PrimaryLabel);
    }

    [Fact]
    public void BuildRenamePromptNamesTheMissingExtensionAndWarnsAboutUnsignedFtif()
    {
        string source = Create("notes");

        var plain = EditorSaveDialogs.BuildRenamePrompt(Mismatch(source, ""), forReplaceSource: false);
        var unsigned = EditorSaveDialogs.BuildRenamePrompt(Mismatch(Create("plain.ftif"), ".ftif"), forReplaceSource: false);

        Assert.Equal(ImportMessageFormats.Format(ImportMessageFormats.RenamePrompt, "notes", Strings.Import_NoExtension, "PNG", "notes.png"), plain!.Message);
        Assert.EndsWith(Strings.Import_RenameNotProject, unsigned!.Message);
    }

    [Fact]
    public void ToOutcomeTurnsRenameFailuresIntoUserMessages()
    {
        string source = Create("photo.tif");
        var mismatch = Mismatch(source);
        string target = Path.Combine(_folder, "photo.png");

        Assert.Equal(ExtensionRenameOutcome.Renamed(target),
            EditorSaveDialogs.ToOutcome(new ExtensionRenameResult.Succeeded(target), mismatch));
        AssertFailure(ImportMessageFormats.Format(ImportMessageFormats.RenameTargetExists, "photo.png"),
            EditorSaveDialogs.ToOutcome(new ExtensionRenameResult.TargetExists(target), mismatch));
        AssertFailure(ImportMessageFormats.Format(ImportMessageFormats.RenameSourceChanged, "photo.tif"),
            EditorSaveDialogs.ToOutcome(new ExtensionRenameResult.SourceChanged(), mismatch));
        AssertFailure(ImportMessageFormats.Format(ImportMessageFormats.RenameInUse, "photo.tif"),
            EditorSaveDialogs.ToOutcome(new ExtensionRenameResult.InUse(source), mismatch));
        AssertFailure("boom", EditorSaveDialogs.ToOutcome(new ExtensionRenameResult.Failed("boom"), mismatch));
    }

    private static void AssertFailure(string message, ExtensionRenameOutcome outcome)
    {
        Assert.Equal(ExtensionRenameStatus.Failed, outcome.Status);
        Assert.Null(outcome.NewPath);
        Assert.Equal(message, outcome.Message);
    }

    private string Create(string name, byte[]? content = null)
    {
        string path = Path.Combine(_folder, name);
        File.WriteAllBytes(path, content ?? Png);
        return path;
    }

    private static ExtensionMismatchException Mismatch(string path, string claimed = ".tif")
    {
        var stamp = new FileStamp(new FileInfo(path).Length, File.GetLastWriteTimeUtc(path));
        var dirId = Path.GetDirectoryName(path) is { Length: > 0 } dir ? FileObjectId.Read(dir) : null;
        return new ExtensionMismatchException(path, claimed, "PNG", ".png", stamp, FileObjectId.Read(path), dirId);
    }
}
