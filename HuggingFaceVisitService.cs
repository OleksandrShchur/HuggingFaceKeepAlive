using System.Diagnostics;
using Microsoft.Playwright;

public sealed class HuggingFaceVisitService(ILogger<HuggingFaceVisitService> logger)
{
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan VisitDuration = TimeSpan.FromSeconds(15);
    private const string AppOrigin = "https://alexraid-youtubestream.hf.space";
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public async Task<VisitResult> VisitAsync(IConfiguration configuration, CancellationToken requestAborted)
    {
        if (!await _runGate.WaitAsync(0, requestAborted))
        {
            return VisitResult.AlreadyRunning;
        }

        var timer = Stopwatch.StartNew();
        logger.LogInformation("Hugging Face visit started");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
            timeout.CancelAfter(TotalTimeout);

            var username = Required(configuration, "HF_USERNAME");
            var password = Required(configuration, "HF_PASSWORD");
            var appUser = Required(configuration, "APP_BASIC_USER");
            var appPassword = Required(configuration, "APP_BASIC_PASSWORD");
            var spaceUrl = Required(configuration, "HF_SPACE_URL");
            var statePath = configuration["STORAGE_STATE_PATH"];

            using var playwright = await Await(Playwright.CreateAsync(), timeout.Token);
            var browser = await Await(playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions
            {
                Headless = true
            }), timeout.Token);

            try
            {
                var contextOptions = new BrowserNewContextOptions
                {
                    HttpCredentials = new HttpCredentials
                    {
                        Username = appUser,
                        Password = appPassword,
                        Origin = AppOrigin
                    }
                };

                if (!string.IsNullOrWhiteSpace(statePath) && File.Exists(statePath))
                {
                    contextOptions.StorageStatePath = statePath;
                }

                var context = await Await(browser.NewContextAsync(contextOptions), timeout.Token);
                try
                {
                    var loginPage = await Await(context.NewPageAsync(), timeout.Token);
                    await Await(loginPage.GotoAsync("https://huggingface.co/login", new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    var usernameInput = loginPage.Locator("input[name='username']");
                    var needsLogin = await Await(usernameInput.IsVisibleAsync(), timeout.Token);
                    if (needsLogin)
                    {
                        await Await(usernameInput.FillAsync(username), timeout.Token);
                        await Await(loginPage.Locator("input[name='password']").FillAsync(password), timeout.Token);
                        await Await(loginPage.Locator("button[type='submit']").ClickAsync(), timeout.Token);

                        try
                        {
                            await Await(loginPage.WaitForURLAsync(url => !url.Contains("/login", StringComparison.OrdinalIgnoreCase), new PageWaitForURLOptions
                            {
                                Timeout = Math.Min(15_000, RemainingMilliseconds(timer))
                            }), timeout.Token);
                        }
                        catch (TimeoutException)
                        {
                            return Fail("login failed", timer);
                        }

                        if (!string.IsNullOrWhiteSpace(statePath))
                        {
                            var fullStatePath = Path.GetFullPath(statePath);
                            Directory.CreateDirectory(Path.GetDirectoryName(fullStatePath)!);
                            await Await(context.StorageStateAsync(new BrowserContextStorageStateOptions
                            {
                                Path = fullStatePath
                            }), timeout.Token);
                        }
                    }

                    var spacePage = await Await(context.NewPageAsync(), timeout.Token);
                    await Await(spacePage.GotoAsync(spaceUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    var pageText = await Await(spacePage.Locator("body").InnerTextAsync(), timeout.Token);
                    if (IsSleeping(pageText))
                    {
                        var restartButton = spacePage.GetByRole(AriaRole.Button, new PageGetByRoleOptions
                        {
                            NameRegex = new System.Text.RegularExpressions.Regex("restart|wake", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                        }).First;
                        if (await Await(restartButton.CountAsync(), timeout.Token) > 0
                            && await Await(restartButton.IsEnabledAsync(), timeout.Token))
                        {
                            await Await(restartButton.ClickAsync(), timeout.Token);
                            await Await(spacePage.WaitForLoadStateAsync(LoadState.DOMContentLoaded, new PageWaitForLoadStateOptions
                            {
                                Timeout = RemainingMilliseconds(timer)
                            }), timeout.Token);
                        }
                    }

                    await Await(spacePage.Locator("iframe").First.WaitForAsync(new LocatorWaitForOptions
                    {
                        State = WaitForSelectorState.Attached,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    pageText = await Await(spacePage.Locator("body").InnerTextAsync(), timeout.Token);
                    var status = ReadStatus(pageText);

                    // Load the app origin in its own page so the context's origin-scoped
                    // HTTP credentials answer the browser's Basic Auth challenge.
                    var appPage = await Await(context.NewPageAsync(), timeout.Token);
                    var appResponse = await Await(appPage.GotoAsync(AppOrigin + "/", new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    if (appResponse?.Status == 401)
                    {
                        return Fail("app basic auth rejected", timer);
                    }

                    await Await(appPage.WaitForTimeoutAsync((float)Math.Min(VisitDuration.TotalMilliseconds, RemainingMilliseconds(timer))), timeout.Token);

                    if (!string.IsNullOrWhiteSpace(statePath))
                    {
                        var fullStatePath = Path.GetFullPath(statePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(fullStatePath)!);
                        await Await(context.StorageStateAsync(new BrowserContextStorageStateOptions
                        {
                            Path = fullStatePath
                        }), timeout.Token);
                    }

                    timer.Stop();
                    logger.LogInformation("Hugging Face visit finished successfully in {DurationMs} ms", timer.ElapsedMilliseconds);
                    return new VisitResult(true, false, spaceUrl, status, timer.ElapsedMilliseconds, null);
                }
                finally
                {
                    await context.CloseAsync();
                }
            }
            finally
            {
                await browser.CloseAsync();
            }
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Fail("timeout", timer);
        }
        catch (TimeoutException)
        {
            return Fail("timeout", timer);
        }
        catch (Exception ex)
        {
            // Keep exception contents out of logs and responses because browser errors
            // can include URLs, page text, or other configuration details.
            logger.LogError("Hugging Face visit failed with exception type {ExceptionType}", ex.GetType().Name);
            timer.Stop();
            logger.LogInformation("Hugging Face visit finished in {DurationMs} ms", timer.ElapsedMilliseconds);
            return new VisitResult(false, false, null, null, timer.ElapsedMilliseconds, "visit failed");
        }
        finally
        {
            _runGate.Release();
        }
    }

    private VisitResult Fail(string error, Stopwatch timer)
    {
        timer.Stop();
        logger.LogError("Hugging Face visit failed: {Error}", error);
        logger.LogInformation("Hugging Face visit finished in {DurationMs} ms", timer.ElapsedMilliseconds);
        return new VisitResult(false, false, null, null, timer.ElapsedMilliseconds, error);
    }

    private static bool IsSleeping(string text) =>
        text.Contains("sleeping", StringComparison.OrdinalIgnoreCase)
        || text.Contains("restart this space", StringComparison.OrdinalIgnoreCase);

    private static string ReadStatus(string text)
    {
        if (IsSleeping(text)) return "Sleeping";
        if (text.Contains("running", StringComparison.OrdinalIgnoreCase)) return "Running";
        if (text.Contains("building", StringComparison.OrdinalIgnoreCase)) return "Building";
        if (text.Contains("paused", StringComparison.OrdinalIgnoreCase)) return "Paused";
        return "Unknown";
    }

    private static string Required(IConfiguration configuration, string key) =>
        configuration[key] is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException("Required configuration is missing");

    private static int RemainingMilliseconds(Stopwatch timer)
    {
        var remaining = TotalTimeout - timer.Elapsed;
        if (remaining <= TimeSpan.Zero) throw new TimeoutException();
        return Math.Max(1, (int)remaining.TotalMilliseconds);
    }

    private static async Task<T> Await<T>(Task<T> task, CancellationToken cancellationToken) =>
        await task.WaitAsync(cancellationToken);

    private static async Task Await(Task task, CancellationToken cancellationToken) =>
        await task.WaitAsync(cancellationToken);
}

public sealed record VisitResult(bool Success, bool Busy, string? SpaceUrl, string? Status, long DurationMs, string? Error)
{
    public static VisitResult AlreadyRunning { get; } = new(false, true, null, null, 0, "visit already in progress");
}
