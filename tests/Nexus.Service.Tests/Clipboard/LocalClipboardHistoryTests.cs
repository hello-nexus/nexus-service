using Nexus.Service.Platform.Clipboard.History;
using Nexus.Service.Transfer;
using Xunit;

namespace Nexus.Service.Tests.Clipboard;

public sealed class LocalClipboardHistoryTests
{
    private static (LocalClipboardHistory History, FakeClipboardSurface Surface) Create(Func<string, bool>? exists = null)
    {
        var surface = new FakeClipboardSurface();
        var history = new LocalClipboardHistory(surface, pathExists: exists ?? (_ => true));
        history.Start();
        return (history, surface);
    }

    [Fact]
    public async Task Start_SeedsFromCurrentClipboard_AndChangesAddItemsNewestFirst()
    {
        var surface = new FakeClipboardSurface { Current = Content.Text("seed") };
        var history = new LocalClipboardHistory(surface);
        history.Start();

        surface.CopyExternally(Content.Text("next"));

        var payload = await history.GetAsync();
        Assert.True(payload.Supported);
        Assert.Equal(new[] { "next", "seed" }, payload.Items.Select(i => i.Text).ToArray());
    }

    [Fact]
    public async Task Tap_WritesTheItem_MovesItToTop_AndIgnoresItsOwnClipboardChange()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Text("first"));
        surface.CopyExternally(Content.Text("second"));
        var first = (await history.GetAsync()).Items[1];
        var readsBefore = surface.ReadCount;

        var outcome = await history.CopyAsync(first.Id);
        // The OS reports the change our own write caused.
        surface.Changed!.Invoke();

        Assert.True(outcome.Ok);
        Assert.Equal(first.Id, outcome.Payload.Items[0].Id);
        Assert.Equal(2, (await history.GetAsync()).Items.Count);
        Assert.Equal(readsBefore, surface.ReadCount);
        Assert.Single(surface.Writes);
    }

    [Fact]
    public async Task ChangeAfterOwnWrite_IsReadAgain()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Text("a"));
        var a = (await history.GetAsync()).Items[0];
        await history.CopyAsync(a.Id);
        var readsBefore = surface.ReadCount;

        surface.CopyExternally(Content.Text("b"));

        Assert.Equal(readsBefore + 1, surface.ReadCount);
        Assert.Equal("b", (await history.GetAsync()).Items[0].Text);
    }

    [Fact]
    public async Task CopyingTheSameThingTwice_KeepsOneItemOnTop()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Text("dup"));
        surface.CopyExternally(Content.Text("other"));
        surface.CopyExternally(Content.Text("dup"));

        var items = (await history.GetAsync()).Items;

        Assert.Equal(new[] { "dup", "other" }, items.Select(i => i.Text).ToArray());
    }

    [Fact]
    public async Task LongText_IsStoredTruncated_WithPreviewAndOriginalCount()
    {
        var (history, surface) = Create();
        var raw = new string('z', TransferInbox.MaxClipboardChars + 500);

        surface.CopyExternally(Content.Text(raw));

        var item = (await history.GetAsync()).Items[0];
        Assert.Equal("text", item.Kind);
        Assert.True(item.Truncated);
        Assert.Equal(raw.Length, item.CharCount);
        Assert.Equal(LocalClipboardHistory.PreviewChars, item.Text!.Length);
        // Only a cut copy is held, so it is listed but cannot be pasted back.
        Assert.False(item.Available);
        var outcome = await history.CopyAsync(item.Id);
        Assert.Equal(ClipboardHistoryErrors.TooLarge, outcome.Error);
        Assert.Equal(409, outcome.Status);
        Assert.Empty(surface.Writes);
    }

    [Fact]
    public async Task Start_ASurfaceThatThrowsOnRead_DoesNotThrow()
    {
        var history = new LocalClipboardHistory(new ThrowingReadSurface());

        history.Start();

        Assert.Empty((await history.GetAsync()).Items);
    }

    [Fact]
    public async Task Pause_IsSavedAndReloadedByTheNextHistory()
    {
        var saved = false;
        var first = new LocalClipboardHistory(new FakeClipboardSurface(), loadPaused: () => saved, savePaused: p => saved = p);
        await first.SetPausedAsync(true);

        var surface = new FakeClipboardSurface { Current = Content.Text("while paused") };
        var second = new LocalClipboardHistory(surface, loadPaused: () => saved, savePaused: p => saved = p);
        second.Start();

        var payload = await second.GetAsync();
        Assert.True(payload.Paused);
        Assert.Empty(payload.Items);
        await second.SetPausedAsync(false);
        Assert.False(saved);
    }

    [Fact]
    public async Task AwaitingPausedValue_CapturesNothingUntilTheOwnerSendsIt()
    {
        var surface = new FakeClipboardSurface { Current = Content.Text("before") };
        var history = new LocalClipboardHistory(surface, awaitPausedValue: true);
        history.Start();
        surface.CopyExternally(Content.Text("during"));

        Assert.Equal(0, surface.ReadCount);
        Assert.Empty((await history.GetAsync()).Items);

        await history.SetPausedAsync(false);

        var items = (await history.GetAsync()).Items;
        Assert.Equal(new[] { "during" }, items.Select(i => i.Text).ToArray());
        surface.CopyExternally(Content.Text("after"));
        Assert.Equal(2, (await history.GetAsync()).Items.Count);
    }

    [Fact]
    public async Task AwaitingPausedValue_StaysPausedWhenTheOwnerSaysPaused()
    {
        var surface = new FakeClipboardSurface { Current = Content.Text("x") };
        var history = new LocalClipboardHistory(surface, awaitPausedValue: true);
        history.Start();

        await history.SetPausedAsync(true);
        surface.CopyExternally(Content.Text("y"));

        var payload = await history.GetAsync();
        Assert.True(payload.Paused);
        Assert.Empty(payload.Items);
        Assert.Equal(0, surface.ReadCount);
    }

    [Fact]
    public async Task AwaitingPausedValue_ValueArrivingDuringSurfaceStart_SeedsExactlyOnce()
    {
        var surface = new CallbackOnStartSurface { Current = Content.Text("seed") };
        var history = new LocalClipboardHistory(surface, awaitPausedValue: true);
        surface.OnStart = () => history.SetPausedAsync(false).GetAwaiter().GetResult();

        history.Start();

        Assert.Equal(1, surface.ReadCount);
        Assert.Equal(new[] { "seed" }, (await history.GetAsync()).Items.Select(i => i.Text).ToArray());
    }

    private sealed class CallbackOnStartSurface : IClipboardSurface
    {
        public Action? OnStart { get; set; }
        public ClipboardContent? Current { get; set; }
        public int ReadCount { get; private set; }
        public bool IsSupported => true;
        public void Start(Action changed) => OnStart?.Invoke();
        public long ChangeToken() => -1;
        public ClipboardContent? Read() { ReadCount++; return Current; }
        public long Write(ClipboardContent content) => -1;
        public void Dispose() { }
    }

    private sealed class ThrowingReadSurface : IClipboardSurface
    {
        public bool IsSupported => true;
        public void Start(Action changed) { }
        public long ChangeToken() => 1;
        public ClipboardContent? Read() => throw new InvalidOperationException("boom");
        public long Write(ClipboardContent content) => -1;
        public void Dispose() { }
    }

    [Fact]
    public async Task TooLargeImage_ListsThumbnailOnly_AndRefusesToCopy()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Image("huge", tooLarge: true));
        var item = (await history.GetAsync()).Items[0];

        var outcome = await history.CopyAsync(item.Id);

        Assert.Equal("image", item.Kind);
        Assert.True(item.Image!.TooLarge);
        Assert.False(item.Available);
        Assert.Equal(ClipboardHistoryErrors.TooLarge, outcome.Error);
        Assert.Equal(409, outcome.Status);
        Assert.Empty(surface.Writes);
        Assert.NotNull(await history.GetThumbnailAsync(item.Id));
    }

    [Fact]
    public async Task Image_CopiesFullPng_AndThumbnailIsOnlyForImages()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Image("ok", pngBytes: 12));
        surface.CopyExternally(Content.Text("t"));
        var items = (await history.GetAsync()).Items;
        var image = items[1];

        var outcome = await history.CopyAsync(image.Id);

        Assert.True(outcome.Ok);
        Assert.Equal(12, ((ImageContent)surface.Writes[0]).Png!.Length);
        Assert.Null(await history.GetThumbnailAsync(items[0].Id));
        Assert.Null(await history.GetThumbnailAsync("nope"));
    }

    [Fact]
    public async Task CutFiles_AreRecopiedAsACopy()
    {
        var (history, surface) = Create();
        surface.CopyExternally(new FilesContent(new[] { "/data/a.txt", "/data/b.txt" }, wasCut: true));
        var item = (await history.GetAsync()).Items[0];

        var outcome = await history.CopyAsync(item.Id);

        Assert.True(outcome.Ok);
        var written = Assert.IsType<FilesContent>(Assert.Single(surface.Writes));
        Assert.False(written.WasCut);
        Assert.Equal(new[] { "/data/a.txt", "/data/b.txt" }, written.Paths);
    }

    [Fact]
    public async Task Files_RestoreOnlyThePathsThatStillExist()
    {
        var (history, surface) = Create(exists: p => p == "/data/keep.txt");
        surface.CopyExternally(Content.Files("/data/keep.txt", "/data/gone.txt"));
        var item = (await history.GetAsync()).Items[0];

        await history.CopyAsync(item.Id);

        Assert.Equal(new[] { "/data/keep.txt" }, ((FilesContent)surface.Writes[0]).Paths);
        Assert.Equal(new[] { true, false }, item.Files!.Select(f => f.Exists).ToArray());
        Assert.True(item.Available);
    }

    [Fact]
    public async Task Files_AllMissing_FailWithMissingFilesAndMarkNotExisting()
    {
        var (history, surface) = Create(exists: _ => false);
        surface.CopyExternally(Content.Files("/data/gone.txt"));
        var item = (await history.GetAsync()).Items[0];

        var outcome = await history.CopyAsync(item.Id);

        Assert.Equal(ClipboardHistoryErrors.MissingFiles, outcome.Error);
        Assert.False(item.Available);
        Assert.False(item.Files![0].Exists);
        Assert.Equal("gone.txt", item.Files[0].Name);
        Assert.Empty(surface.Writes);
    }

    [Fact]
    public async Task Copy_UnknownId_Is404_AndWriteFailureIs500()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Text("x"));
        var id = (await history.GetAsync()).Items[0].Id;
        surface.WriteFails = true;

        var unknown = await history.CopyAsync("missing");
        var failed = await history.CopyAsync(id);

        Assert.Equal((ClipboardHistoryErrors.NotFound, 404), (unknown.Error, unknown.Status));
        Assert.Equal((ClipboardHistoryErrors.Failed, 500), (failed.Error, failed.Status));
    }

    [Fact]
    public async Task Paused_SkipsCaptures_UntilResumed()
    {
        var (history, surface) = Create();
        await history.SetPausedAsync(true);

        surface.CopyExternally(Content.Text("while paused"));
        var paused = await history.GetAsync();
        await history.SetPausedAsync(false);
        surface.CopyExternally(Content.Text("after"));
        var resumed = await history.GetAsync();

        Assert.True(paused.Paused);
        Assert.Empty(paused.Items);
        Assert.False(resumed.Paused);
        Assert.Equal(new[] { "after" }, resumed.Items.Select(i => i.Text).ToArray());
    }

    [Fact]
    public async Task PrivateOrUnreadableClipboard_AddsNothing()
    {
        var (history, surface) = Create();

        // Surfaces return null for exclusion-flagged and unsupported formats.
        surface.CopyExternally(null!);

        Assert.Empty((await history.GetAsync()).Items);
    }

    [Fact]
    public async Task RemoveAndClear_UpdateThePayloadAndRaiseChanged()
    {
        var (history, surface) = Create();
        surface.CopyExternally(Content.Text("a"));
        surface.CopyExternally(Content.Text("b"));
        var changed = 0;
        history.Changed += () => changed++;
        var top = (await history.GetAsync()).Items[0];

        var afterRemove = await history.RemoveAsync(top.Id);
        var afterClear = await history.ClearAsync();

        Assert.Single(afterRemove.Payload.Items);
        Assert.Empty(afterClear.Payload.Items);
        Assert.Equal(2, changed);
    }

    [Fact]
    public async Task UnsupportedSurface_ReportsUnsupportedWithNoItems()
    {
        var surface = new FakeClipboardSurface { Supported = false, Current = Content.Text("x") };
        var history = new LocalClipboardHistory(surface);
        history.Start();

        var payload = await history.GetAsync();
        var outcome = await history.CopyAsync("anything");

        Assert.False(payload.Supported);
        Assert.Empty(payload.Items);
        Assert.Equal(ClipboardHistoryErrors.Unsupported, outcome.Error);
    }
}
