using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.Playwright;

public sealed partial class HuggingFaceVisitService(ILogger<HuggingFaceVisitService> logger)
{
    private static readonly TimeSpan TotalTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan VisitDuration = TimeSpan.FromSeconds(15);
    private const string AppOrigin = "https://alexraid-youtubestream.hf.space";
    private readonly SemaphoreSlim _runGate = new(1, 1);

    public bool TryStartVisit(IConfiguration configuration, CancellationToken shutdownToken)
    {
        if (!_runGate.Wait(0))
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ExecuteVisitAsync(configuration, shutdownToken);
            }
            catch (Exception ex)
            {
                logger.LogError("Unhandled error in background Hugging Face visit: {ExceptionType}: {Message}",
                    ex.GetType().Name, SanitizeMessage(ex.Message));
            }
            finally
            {
                _runGate.Release();
            }
        }, CancellationToken.None);

        return true;
    }

    public async Task<VisitResult> VisitAsync(IConfiguration configuration, CancellationToken cancellationToken)
    {
        if (!await _runGate.WaitAsync(0, cancellationToken))
        {
            return VisitResult.AlreadyRunning;
        }

        try
        {
            return await ExecuteVisitAsync(configuration, cancellationToken);
        }
        finally
        {
            _runGate.Release();
        }
    }

    private async Task<VisitResult> ExecuteVisitAsync(IConfiguration configuration, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        var step = "initializing";
        logger.LogInformation("Hugging Face visit started");

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TotalTimeout);

            var username = Required(configuration, "HF_USERNAME");
            var password = Required(configuration, "HF_PASSWORD");
            var appUser = Required(configuration, "APP_BASIC_USER");
            var appPassword = Required(configuration, "APP_BASIC_PASSWORD");
            var spaceUrl = Required(configuration, "HF_SPACE_URL");
            var statePath = configuration["STORAGE_STATE_PATH"];

            step = "launching browser";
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

                step = "creating browser context";
                var context = await Await(browser.NewContextAsync(contextOptions), timeout.Token);
                try
                {
                    step = "opening login page";
                    var loginPage = await Await(context.NewPageAsync(), timeout.Token);
                    var loginResponse = await Await(loginPage.GotoAsync("https://huggingface.co/login", new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    if (loginResponse is null || loginResponse.Status >= 400)
                    {
                        return Fail($"login page returned HTTP {loginResponse?.Status}", timer);
                    }

                    var usernameInput = loginPage.Locator("input[name='username']");
                    var needsLogin = await Await(usernameInput.IsVisibleAsync(), timeout.Token);
                    if (!needsLogin && loginPage.Url.Contains("/login", StringComparison.OrdinalIgnoreCase))
                    {
                        return Fail("login form not visible", timer);
                    }

                    if (needsLogin)
                    {
                        step = "submitting login";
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
                            step = "saving login state";
                            var fullStatePath = Path.GetFullPath(statePath);
                            Directory.CreateDirectory(Path.GetDirectoryName(fullStatePath)!);
                            await Await(context.StorageStateAsync(new BrowserContextStorageStateOptions
                            {
                                Path = fullStatePath
                            }), timeout.Token);
                        }
                    }

                    step = "opening space page";
                    var spacePage = await Await(context.NewPageAsync(), timeout.Token);
                    var spaceResponse = await Await(spacePage.GotoAsync(spaceUrl, new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    if (spaceResponse is null || spaceResponse.Status >= 400)
                    {
                        return Fail($"space page returned HTTP {spaceResponse?.Status}", timer);
                    }

                    var pageText = await Await(spacePage.Locator("body").InnerTextAsync(), timeout.Token);
                    if (IsSleeping(pageText))
                    {
                        step = "waking sleeping space";
                        var restartButton = spacePage.GetByRole(AriaRole.Button, new PageGetByRoleOptions
                        {
                            NameRegex = new Regex("restart|wake", RegexOptions.IgnoreCase)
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

                    step = "waiting for space iframe";
                    await Await(spacePage.Locator("iframe").First.WaitForAsync(new LocatorWaitForOptions
                    {
                        State = WaitForSelectorState.Attached,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    pageText = await Await(spacePage.Locator("body").InnerTextAsync(), timeout.Token);
                    var status = ReadStatus(pageText);

                    // Load the app origin in its own page so the context's origin-scoped
                    // HTTP credentials answer the browser's Basic Auth challenge.
                    step = "opening app page";
                    var appPage = await Await(context.NewPageAsync(), timeout.Token);
                    var appResponse = await Await(appPage.GotoAsync(AppOrigin + "/", new PageGotoOptions
                    {
                        WaitUntil = WaitUntilState.DOMContentLoaded,
                        Timeout = RemainingMilliseconds(timer)
                    }), timeout.Token);

                    if (appResponse is null)
                    {
                        return Fail("app returned no response", timer);
                    }

                    if (appResponse.Status == 401)
                    {
                        return Fail("app basic auth rejected", timer);
                    }

                    if (appResponse.Status >= 400)
                    {
                        return Fail($"app returned HTTP {appResponse.Status}", timer);
                    }

                    step = "holding visit open";
                    await Await(appPage.WaitForTimeoutAsync((float)Math.Min(VisitDuration.TotalMilliseconds, RemainingMilliseconds(timer))), timeout.Token);

                    if (!string.IsNullOrWhiteSpace(statePath))
                    {
                        step = "saving final state";
                        var fullStatePath = Path.GetFullPath(statePath);
                        Directory.CreateDirectory(Path.GetDirectoryName(fullStatePath)!);
                        await Await(context.StorageStateAsync(new BrowserContextStorageStateOptions
                        {
                            Path = fullStatePath
                        }), timeout.Token);
                    }

                    timer.Stop();
                    logger.LogInformation("Hugging Face visit finished successfully in {DurationMs} ms (status: {Status})", timer.ElapsedMilliseconds, status);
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return Fail($"canceled during {step}", timer);
        }
        catch (OperationCanceledException)
        {
            return Fail($"timeout during {step}", timer);
        }
        catch (TimeoutException)
        {
            return Fail($"timeout during {step}", timer);
        }
        catch (Exception ex)
        {
            // Keep URLs and page contents out of logs and responses because browser errors
            // can include configuration or sensitive details.
            logger.LogError("Hugging Face visit failed during {Step} with {ExceptionType}: {Message}",
                step, ex.GetType().Name, SanitizeMessage(ex.Message));
            timer.Stop();
            logger.LogInformation("Hugging Face visit finished in {DurationMs} ms", timer.ElapsedMilliseconds);
            return new VisitResult(false, false, null, null, timer.ElapsedMilliseconds, "visit failed");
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

    private static string SanitizeMessage(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return string.Empty;
        var firstLine = message.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        return UrlPattern().Replace(firstLine, "<url>");
    }

    [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlPattern();
}

public sealed record VisitResult(bool Success, bool Busy, string? SpaceUrl, string? Status, long DurationMs, string? Error)
{
    public static VisitResult AlreadyRunning { get; } = new(false, true, null, null, 0, "visit already in progress");
}
