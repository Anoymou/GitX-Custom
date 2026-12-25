using System.Runtime.InteropServices.WindowsRuntime;
using GitX.Client;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.UI;

namespace GitX.Desktop;

public sealed partial class MainWindow
{
    private static WriteableBitmap? checkerboardLight;
    private static WriteableBitmap? checkerboardDark;

    private sealed record DecodedImageSide(BitmapImage Bitmap, uint PixelWidth, uint PixelHeight, long ByteSize)
    {
        public string Dimensions => $"{PixelWidth} × {PixelHeight}";
    }

    private static WriteableBitmap GetCheckerboard(bool dark)
    {
        ref var cache = ref (dark ? ref checkerboardDark : ref checkerboardLight);
        if (cache != null) return cache;

        const int w = 240, h = 160, tile = 10;
        var bmp = new WriteableBitmap(w, h);
        var pixels = new byte[w * h * 4];
        byte c1 = dark ? (byte)32 : (byte)242;
        byte c2 = dark ? (byte)46 : (byte)222;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                byte v = ((x / tile) + (y / tile)) % 2 == 0 ? c1 : c2;
                int i = (y * w + x) * 4;
                pixels[i] = v;
                pixels[i + 1] = v;
                pixels[i + 2] = v;
                pixels[i + 3] = 255;
            }
        }
        using (var stream = bmp.PixelBuffer.AsStream())
            stream.Write(pixels, 0, pixels.Length);
        return cache = bmp;
    }

    private static async Task<DecodedImageSide?> DecodeImageSideAsync(ImageSideData side)
    {
        if (!side.HasBytes || side.Bytes == null) return null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(side.Bytes);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            stream.Seek(0);

            var decoder = await BitmapDecoder.CreateAsync(stream);
            uint realW = decoder.OrientedPixelWidth;
            uint realH = decoder.OrientedPixelHeight;
            if (realW == 0 || realH == 0)
            {
                realW = decoder.PixelWidth;
                realH = decoder.PixelHeight;
            }

            stream.Seek(0);
            var bitmap = new BitmapImage();
            if (realW > ImageDiff.DefaultMaxDecodePixels || realH > ImageDiff.DefaultMaxDecodePixels)
            {
                if (realW >= realH) bitmap.DecodePixelWidth = ImageDiff.DefaultMaxDecodePixels;
                else bitmap.DecodePixelHeight = ImageDiff.DefaultMaxDecodePixels;
            }
            await bitmap.SetSourceAsync(stream);
            return new(bitmap, realW, realH, side.ByteSize);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSizeDelta(long oldBytes, long newBytes)
    {
        long diff = newBytes - oldBytes;
        if (diff == 0) return "";
        if (oldBytes > 0)
        {
            double pct = (double)diff / oldBytes * 100.0;
            return $"{pct:+0.0;-0.0}%";
        }
        return "+" + FormatBytes(diff);
    }

    private async Task<UIElement> BuildImageDiffPanelAsync(
        Repository targetRepo,
        ImageDiffSource source,
        CancellationToken token,
        bool forceLoad = false)
    {
        var dark = IsDark;
        var host = new Grid { RowSpacing = 8 };
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        host.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        host.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var data = await targetRepo.LoadImageDiffAsync(source, forceLoad: forceLoad, token: token);
        token.ThrowIfCancellationRequested();

        var oldImg = await DecodeImageSideAsync(data.Old);
        var newImg = await DecodeImageSideAsync(data.New);
        token.ThrowIfCancellationRequested();

        if (data.IsTooLarge && oldImg == null && newImg == null)
        {
            var warnPanel = new StackPanel
            {
                Spacing = 10,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            warnPanel.Children.Add(new FontIcon { Glyph = "\uE7BA", FontSize = 28, Foreground = GitXPalette.GetBrush(Color.FromArgb(255, 0xF5, 0x9E, 0x0B)) });
            warnPanel.Children.Add(new TextBlock
            {
                Text = T($"图片体积较大（{FormatBytes(data.LargestTooLargeBytes)}）", $"Large image ({FormatBytes(data.LargestTooLargeBytes)})"),
                FontSize = 13, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
            });
            warnPanel.Children.Add(new TextBlock
            {
                Text = T("默认跳过超过 20 MB 的图片自动解码以节省内存。", "Images over 20 MB are skipped automatically to keep memory low."),
                FontSize = 11.5, Foreground = GitXPalette.TextSecondary(dark), HorizontalAlignment = HorizontalAlignment.Center
            });
            var loadBtn = new Button
            {
                Content = T("仍要加载预览", "Load Preview Anyway"),
                CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 6, 14, 6),
                HorizontalAlignment = HorizontalAlignment.Center,
                Background = GitXPalette.AccentSoftBrush(dark), Foreground = GitXPalette.AccentBrush(dark),
                BorderThickness = new Thickness(0)
            };
            var container = new Border();
            loadBtn.Click += async (_, _) =>
            {
                container.Child = new ProgressRing { IsActive = true, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                try { container.Child = await BuildImageDiffPanelAsync(targetRepo, source, lifetime.Token, forceLoad: true); }
                catch (Exception ex) { container.Child = Note(ex.Message); }
            };
            warnPanel.Children.Add(loadBtn);
            container.Child = warnPanel;
            return container;
        }

        if (oldImg == null && newImg == null)
        {
            return new TextBlock
            {
                Text = T("暂不支持预览此图片格式", "Unable to preview this image format"),
                Foreground = GitXPalette.TextSecondary(dark),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        }

        bool showChecker = true;
        double zoom = 1.0;
        double swipeRatio = 0.5;
        double onionOpacity = 0.5;

        var stage = new Grid();
        Grid.SetRow(stage, 1);
        host.Children.Add(stage);

        void RenderStage()
        {
            stage.Children.Clear();
            var mode = State.ImageDiffMode is "sideBySide" or "swipe" or "onionSkin" ? State.ImageDiffMode : "sideBySide";

            Border MakeCheckerCanvas(UIElement inner)
            {
                var bgGrid = new Grid();
                if (showChecker)
                    bgGrid.Children.Add(new Image { Source = GetCheckerboard(dark), Stretch = Stretch.UniformToFill, Opacity = 0.9 });
                bgGrid.Children.Add(inner);
                return new Border
                {
                    Background = GitXPalette.PillBrush(dark),
                    BorderBrush = GitXPalette.BorderBrush(dark),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    Child = bgGrid
                };
            }

            if (oldImg == null || newImg == null)
            {
                var side = newImg ?? oldImg!;
                bool added = newImg != null;
                var img = new Image { Source = side.Bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                if (zoom > 1.01) { img.Width = Math.Min(2400, side.PixelWidth * zoom); img.Height = Math.Min(2400, side.PixelHeight * zoom); }
                var view = new ScrollViewer
                {
                    Content = img,
                    HorizontalScrollBarVisibility = zoom > 1.01 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
                    VerticalScrollBarVisibility = zoom > 1.01 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
                };
                var wrap = new Grid { RowSpacing = 6 };
                wrap.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                wrap.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                var badgeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                badgeRow.Children.Add(GitXPalette.CreatePillBadge(
                    added ? T("新增图片", "Added Image") : T("已删除图片", "Deleted Image"),
                    GitXPalette.ChangeColor(added ? 'A' : 'D', dark),
                    GitXPalette.ChangeSoftBrush(added ? 'A' : 'D', dark).Color, 10.5));
                badgeRow.Children.Add(new TextBlock { Text = $"{side.Dimensions}  ·  {FormatBytes(side.ByteSize)}", FontFamily = GitXPalette.MonoFont, FontSize = 11, Foreground = GitXPalette.TextSecondary(dark), VerticalAlignment = VerticalAlignment.Center });
                wrap.Children.Add(badgeRow);
                var canvas = MakeCheckerCanvas(view);
                Grid.SetRow(canvas, 1);
                wrap.Children.Add(canvas);
                stage.Children.Add(wrap);
                return;
            }

            if (mode == "sideBySide")
            {
                var split = new Grid { ColumnSpacing = 10 };
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                split.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                Border MakeCard(DecodedImageSide side, string title, Color dotColor, string? delta)
                {
                    var cardGrid = new Grid { RowSpacing = 6 };
                    cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                    cardGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                    cardGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                    var head = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                    head.Children.Add(new Border { Width = 7, Height = 7, CornerRadius = new CornerRadius(4), Background = GitXPalette.GetBrush(dotColor), VerticalAlignment = VerticalAlignment.Center });
                    head.Children.Add(new TextBlock { Text = title, FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
                    if (!string.IsNullOrEmpty(delta))
                    {
                        bool smaller = newImg.ByteSize < oldImg.ByteSize;
                        var tint = smaller ? Color.FromArgb(255, 0x10, 0xB9, 0x81) : Color.FromArgb(255, 0xF5, 0x9E, 0x0B);
                        head.Children.Add(GitXPalette.CreatePillBadge(delta, tint, Color.FromArgb(30, tint.R, tint.G, tint.B), 10));
                    }
                    cardGrid.Children.Add(head);

                    var img = new Image { Source = side.Bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                    var canvas = MakeCheckerCanvas(new ScrollViewer { Content = img, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
                    Grid.SetRow(canvas, 1);
                    cardGrid.Children.Add(canvas);

                    var foot = new TextBlock { Text = $"{side.Dimensions}  ·  {FormatBytes(side.ByteSize)}", FontFamily = GitXPalette.MonoFont, FontSize = 10.5, Foreground = GitXPalette.TextSecondary(dark) };
                    Grid.SetRow(foot, 2);
                    cardGrid.Children.Add(foot);

                    return new Border
                    {
                        Background = GitXPalette.CardBrush(dark), BorderBrush = GitXPalette.BorderBrush(dark),
                        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(11), Padding = new Thickness(10, 8, 10, 8),
                        Child = cardGrid
                    };
                }

                split.Children.Add(MakeCard(oldImg, T("旧版本 (Before)", "Before"), Color.FromArgb(255, 0xEF, 0x44, 0x44), null));
                var afterCard = MakeCard(newImg, T("新版本 (After)", "After"), Color.FromArgb(255, 0x10, 0xB9, 0x81), FormatSizeDelta(oldImg.ByteSize, newImg.ByteSize));
                Grid.SetColumn(afterCard, 1);
                split.Children.Add(afterCard);
                stage.Children.Add(split);
                return;
            }

            if (mode == "swipe")
            {
                var swipeGrid = new Grid { RowSpacing = 6 };
                swipeGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                swipeGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var overlay = new Grid();
                var bottomNew = new Image { Source = newImg.Bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var topOld = new Image { Source = oldImg.Bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                var clipRect = new RectangleGeometry();
                topOld.Clip = clipRect;
                overlay.Children.Add(bottomNew);
                overlay.Children.Add(topOld);

                var dividerLine = new Border { Width = 2, Background = GitXPalette.WhiteBrush, HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
                overlay.Children.Add(dividerLine);

                void UpdateSwipeClip()
                {
                    double w = overlay.ActualWidth;
                    double h = overlay.ActualHeight;
                    if (w <= 0 || h <= 0) return;
                    double x = w * Math.Clamp(swipeRatio, 0, 1);
                    clipRect.Rect = new Windows.Foundation.Rect(0, 0, x, h);
                    dividerLine.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
                }
                overlay.SizeChanged += (_, _) => UpdateSwipeClip();

                var slider = new Slider { Minimum = 0, Maximum = 100, Value = swipeRatio * 100, VerticalAlignment = VerticalAlignment.Center };
                slider.ValueChanged += (_, e) => { swipeRatio = e.NewValue / 100.0; UpdateSwipeClip(); };

                var canvas = MakeCheckerCanvas(overlay);
                swipeGrid.Children.Add(canvas);

                var footRow = new Grid { ColumnSpacing = 8 };
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footRow.Children.Add(new TextBlock { Text = T("旧版本", "Before"), FontSize = 11, Foreground = GitXPalette.ChangeBrush('U', dark), VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(slider, 1);
                footRow.Children.Add(slider);
                var afterLbl = new TextBlock { Text = T("新版本", "After"), FontSize = 11, Foreground = GitXPalette.ChangeBrush('A', dark), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(afterLbl, 2);
                footRow.Children.Add(afterLbl);
                Grid.SetRow(footRow, 1);
                swipeGrid.Children.Add(footRow);

                stage.Children.Add(swipeGrid);
                return;
            }

            // Onion skin mode
            {
                var onionGrid = new Grid { RowSpacing = 6 };
                onionGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                onionGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var overlay = new Grid();
                overlay.Children.Add(new Image { Source = oldImg.Bitmap, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center });
                var topNew = new Image { Source = newImg.Bitmap, Stretch = Stretch.Uniform, Opacity = onionOpacity, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                overlay.Children.Add(topNew);
                onionGrid.Children.Add(MakeCheckerCanvas(overlay));

                var pctText = new TextBlock { Text = $"{(int)Math.Round(onionOpacity * 100)}%", FontFamily = GitXPalette.MonoFont, FontSize = 11, Width = 38, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                var slider = new Slider { Minimum = 0, Maximum = 100, Value = onionOpacity * 100, VerticalAlignment = VerticalAlignment.Center };
                slider.ValueChanged += (_, e) =>
                {
                    onionOpacity = e.NewValue / 100.0;
                    topNew.Opacity = onionOpacity;
                    pctText.Text = $"{(int)Math.Round(e.NewValue)}%";
                };

                var footRow = new Grid { ColumnSpacing = 8 };
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                footRow.Children.Add(new TextBlock { Text = T("旧图 0%", "Old 0%"), FontSize = 11, Foreground = GitXPalette.TextSecondary(dark), VerticalAlignment = VerticalAlignment.Center });
                Grid.SetColumn(slider, 1);
                footRow.Children.Add(slider);
                var newLbl = new TextBlock { Text = T("新图 100%", "New 100%"), FontSize = 11, Foreground = GitXPalette.TextSecondary(dark), VerticalAlignment = VerticalAlignment.Center };
                Grid.SetColumn(newLbl, 2);
                footRow.Children.Add(newLbl);
                Grid.SetColumn(pctText, 3);
                footRow.Children.Add(pctText);
                Grid.SetRow(footRow, 1);
                onionGrid.Children.Add(footRow);

                stage.Children.Add(onionGrid);
            }
        }

        // Top mode selector (only when both old & new images exist)
        if (oldImg != null && newImg != null)
        {
            var topRow = new Grid { ColumnSpacing = 8 };
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            topRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var metaText = $"{T("旧", "Old")}: {oldImg.Dimensions} ({FormatBytes(oldImg.ByteSize)})  →  {T("新", "New")}: {newImg.Dimensions} ({FormatBytes(newImg.ByteSize)})";
            topRow.Children.Add(new TextBlock { Text = metaText, FontFamily = GitXPalette.MonoFont, FontSize = 11, Foreground = GitXPalette.TextSecondary(dark), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

            var modeHost = new Border();
            void RenderModeBar()
            {
                modeHost.Child = SheetSegmentedControl(
                    [("sideBySide", T("并排", "Side-by-Side")), ("swipe", T("卷帘", "Swipe")), ("onionSkin", T("叠加", "Onion"))],
                    State.ImageDiffMode,
                    picked =>
                    {
                        State.ImageDiffMode = picked;
                        Save();
                        RenderModeBar();
                        RenderStage();
                    },
                    fullWidth: false);
            }
            RenderModeBar();
            Grid.SetColumn(modeHost, 1);
            topRow.Children.Add(modeHost);
            host.Children.Add(topRow);
        }

        // Bottom controls
        var bottom = new Grid { ColumnSpacing = 8 };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var checkerBtn = new ToggleSwitch { IsOn = showChecker, OnContent = T("棋盘底纹", "Checkerboard"), OffContent = T("纯色底", "Solid"), MinWidth = 0, FontSize = 11 };
        checkerBtn.Toggled += (_, _) => { showChecker = checkerBtn.IsOn; RenderStage(); };
        bottom.Children.Add(checkerBtn);

        if (oldImg == null || newImg == null)
        {
            var zoomPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            var zoomLabel = new TextBlock { Text = "100%", FontFamily = GitXPalette.MonoFont, FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Width = 42, TextAlignment = TextAlignment.Center };
            var minusBtn = new Button { Content = "−", Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(6) };
            var plusBtn = new Button { Content = "+", Padding = new Thickness(8, 2, 8, 2), CornerRadius = new CornerRadius(6) };
            var fitBtn = new Button { Content = T("适应窗口", "Fit"), Padding = new Thickness(9, 2, 9, 2), CornerRadius = new CornerRadius(6), FontSize = 11 };
            minusBtn.Click += (_, _) => { zoom = Math.Max(0.5, zoom - 0.25); zoomLabel.Text = $"{(int)(zoom * 100)}%"; RenderStage(); };
            plusBtn.Click += (_, _) => { zoom = Math.Min(4.0, zoom + 0.25); zoomLabel.Text = $"{(int)(zoom * 100)}%"; RenderStage(); };
            fitBtn.Click += (_, _) => { zoom = 1.0; zoomLabel.Text = "100%"; RenderStage(); };
            zoomPanel.Children.Add(minusBtn);
            zoomPanel.Children.Add(zoomLabel);
            zoomPanel.Children.Add(plusBtn);
            zoomPanel.Children.Add(fitBtn);
            Grid.SetColumn(zoomPanel, 2);
            bottom.Children.Add(zoomPanel);
        }
        Grid.SetRow(bottom, 2);
        host.Children.Add(bottom);

        RenderStage();
        return host;
    }
}
