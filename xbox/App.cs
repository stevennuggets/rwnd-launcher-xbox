using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Threading;
using System.Threading.Tasks;
using QRCoder;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media.Imaging;

namespace RwndXbox;

public static class Program
{
    static void Main() => Application.Start(_ => new App());
}

// Plain functional UI: RWND sign-in (Discord / Steam) and the Steam game download. No in-game features.
public sealed class App : Application
{
    readonly RwndAccount account = new();
    readonly string gameFolder = Path.Combine(ApplicationData.Current.LocalFolder.Path, "Game");
    CancellationTokenSource? running;
    TaskCompletionSource<string>? pendingCode;
    CoreDispatcher dispatcher = null!;

    readonly TextBlock accountText = Text(""), statusText = Text(""), progressText = Text(""), codePrompt = Text("");
    readonly Button discordButton = new() { Content = "Sign in with Discord" },
        steamSignInButton = new() { Content = "Sign in with Steam", Visibility = Visibility.Collapsed },
        signOutButton = new() { Content = "Sign out", Visibility = Visibility.Collapsed },
        downloadButton = new() { Content = "Download with Steam account" },
        qrButton = new() { Content = "Download with Steam QR code" },
        savedButton = new() { Visibility = Visibility.Collapsed },
        forgetButton = new() { Content = "Forget saved Steam sign-in", Visibility = Visibility.Collapsed },
        stopButton = new() { Content = "Stop", IsEnabled = false },
        submitButton = new() { Content = "Submit code" };
    readonly TextBox userBox = new() { Header = "Steam account name", Width = 420, HorizontalAlignment = HorizontalAlignment.Left },
        codeBox = new() { Width = 220, HorizontalAlignment = HorizontalAlignment.Left };
    readonly PasswordBox passwordBox = new() { Header = "Steam password", Width = 420, HorizontalAlignment = HorizontalAlignment.Left };
    readonly CheckBox rememberBox = new() { Content = "Remember Steam sign-in", IsChecked = true };
    readonly StackPanel codePanel = new() { Spacing = 8, Visibility = Visibility.Collapsed };
    readonly Image qrImage = new() { Width = 260, Height = 260, HorizontalAlignment = HorizontalAlignment.Left, Visibility = Visibility.Collapsed };
    readonly ProgressBar progressBar = new() { Maximum = 1, Width = 600, HorizontalAlignment = HorizontalAlignment.Left };

    public App()
    {
        // Gamepad focus navigation instead of the Xbox mouse cursor.
        RequiresPointerMode = ApplicationRequiresPointerMode.WhenRequested;
        SelfCheck();
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Window.Current.Content != null) { Window.Current.Activate(); return; }
        dispatcher = Window.Current.Dispatcher;
        codePanel.Children.Add(codePrompt);
        codePanel.Children.Add(codeBox);
        codePanel.Children.Add(submitButton);

        var page = new StackPanel { Spacing = 12, Padding = new Thickness(48, 27, 48, 27) };
        page.Children.Add(new TextBlock { Text = "RWND for XBOX", FontSize = 40 });
        page.Children.Add(Heading("RWND account"));
        page.Children.Add(accountText);
        page.Children.Add(Row(discordButton, steamSignInButton, signOutButton));
        page.Children.Add(Heading("Game download: Para Bellum (Y3S2), about 64 GB"));
        page.Children.Add(Text("Files go to " + gameFolder));
        page.Children.Add(userBox);
        page.Children.Add(passwordBox);
        page.Children.Add(rememberBox);
        page.Children.Add(Row(downloadButton, qrButton, savedButton, stopButton));
        page.Children.Add(forgetButton);
        page.Children.Add(codePanel);
        page.Children.Add(qrImage);
        page.Children.Add(statusText);
        page.Children.Add(progressBar);
        page.Children.Add(progressText);
        Window.Current.Content = new ScrollViewer { Content = page };
        Window.Current.Activate();

        discordButton.Click += (_, _) => SignIn(SignInProvider.Discord);
        steamSignInButton.Click += (_, _) => SignIn(SignInProvider.Steam);
        signOutButton.Click += async (_, _) => { await account.SignOut(); ShowAccount(null); };
        downloadButton.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(userBox.Text)) { statusText.Text = "Enter your Steam account name."; return; }
            Download(userBox.Text.Trim(), passwordBox.Password, qr: false);
        };
        qrButton.Click += (_, _) => Download(null, null, qr: true);
        savedButton.Click += (_, _) => Download(null, null, qr: false);
        forgetButton.Click += (_, _) => { SteamGame.Forget(); ShowSavedSteam(); };
        stopButton.Click += (_, _) => running?.Cancel();
        submitButton.Click += (_, _) => pendingCode?.TrySetResult(codeBox.Text.Trim());

        ShowAccount(null);
        ShowSavedSteam();
        steamSignInButton.Visibility = await RwndAccount.SteamProviderOn() ? Visibility.Visible : Visibility.Collapsed;
        await Run("Signing in to RWND", async cancel =>
        {
            if (await account.Resume(cancel)) await ShowProfile(cancel);
            statusText.Text = "";
        });
    }

    void SignIn(SignInProvider provider) => _ = Run($"Signing in with {provider}. Finish in the browser, then come back.",
        async cancel =>
        {
            await account.SignIn(provider, cancel);
            await ShowProfile(cancel);
            statusText.Text = "Signed in.";
        });

    async Task ShowProfile(CancellationToken cancel)
    {
        var me = await account.Me(cancel);
        string name = me["displayName"]?.ToString() ?? account.Session!.DisplayName;
        ShowAccount(await account.NeedsInvite(cancel)
            ? $"Signed in as {name}. RWND is invite-only right now. Redeem your invite code at rwnd.gg/download to play."
            : $"Signed in as {name}.");
    }

    void ShowAccount(string? text)
    {
        accountText.Text = text ?? "Not signed in.";
        signOutButton.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void ShowSavedSteam()
    {
        string? saved = SteamGame.RememberedAccount();
        savedButton.Content = $"Download as {saved}";
        savedButton.Visibility = forgetButton.Visibility = saved == null ? Visibility.Collapsed : Visibility.Visible;
    }

    void Download(string? user, string? password, bool qr) => _ = Run("Starting download", async cancel =>
    {
        var steam = new SteamGame
        {
            AskCode = AskCode,
            Status = s => Ui(() => statusText.Text = s),
            QrUrl = url => Ui(() => ShowQr(url)),
            Progress = new Progress<(long Done, long Total, string File)>(p =>
            {
                progressBar.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
                progressText.Text = $"{p.Done / 1073741824.0:0.0} of {p.Total / 1073741824.0:0.0} GB  ·  {p.File}";
            }),
        };
        // Steam stops sending if the console sleeps mid-download.
        var awake = new Windows.System.Display.DisplayRequest();
        awake.RequestActive();
        try { await steam.Download(user, password, qr, rememberBox.IsChecked == true, gameFolder, cancel); }
        finally { awake.RequestRelease(); passwordBox.Password = ""; ShowSavedSteam(); }
    });

    Task<string> AskCode(string prompt, bool retry)
    {
        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        running?.Token.Register(() => tcs.TrySetCanceled());
        Ui(() =>
        {
            pendingCode = tcs;
            codePrompt.Text = retry ? "That code was wrong. " + prompt : prompt;
            codeBox.Text = "";
            codePanel.Visibility = Visibility.Visible;
            codeBox.Focus(FocusState.Programmatic);
        });
        return tcs.Task.ContinueWith(t =>
        {
            Ui(() => codePanel.Visibility = Visibility.Collapsed);
            return t;
        }).Unwrap();
    }

    async void ShowQr(string? url)
    {
        qrImage.Visibility = url == null ? Visibility.Collapsed : Visibility.Visible;
        if (url == null) return;
        byte[] png = new PngByteQRCode(new QRCodeGenerator().CreateQrCode(url, QRCodeGenerator.ECCLevel.L)).GetGraphic(8);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        var bitmap = new BitmapImage();
        await bitmap.SetSourceAsync(stream);
        qrImage.Source = bitmap;
    }

    // One task at a time, like the desktop launcher's task_ flag. Runs on the UI thread.
    async Task Run(string status, Func<CancellationToken, Task> work)
    {
        if (running != null) return;
        using var cts = running = new CancellationTokenSource();
        Busy(true);
        statusText.Text = status;
        try { await work(cts.Token); }
        catch (OperationCanceledException) { statusText.Text = "Stopped. Start again to resume."; }
        catch (Exception e) { statusText.Text = e.Message; }
        finally
        {
            running = null;
            pendingCode = null;
            codePanel.Visibility = Visibility.Collapsed;
            Busy(false);
        }
    }

    void Busy(bool busy)
    {
        foreach (var b in new Control[] { discordButton, steamSignInButton, signOutButton, downloadButton, qrButton, savedButton, forgetButton })
            b.IsEnabled = !busy;
        stopButton.IsEnabled = busy;
    }

    void Ui(Action action) => _ = dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => action());

    static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    static TextBlock Heading(string text) => new() { Text = text, FontSize = 24, Margin = new Thickness(0, 16, 0, 0) };
    static StackPanel Row(params UIElement[] items)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (var item in items) row.Children.Add(item);
        return row;
    }

    [Conditional("DEBUG")]
    static void SelfCheck()
    {
        Debug.Assert(SteamGame.Adler("Wikipedia"u8) == 0x11DD0397, "Steam chunk checksum");
        Debug.Assert(SteamGame.Adler(ReadOnlySpan<byte>.Empty) == 0, "Steam chunk checksum, empty");
    }
}
