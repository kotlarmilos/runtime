// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Xunit.Abstractions;
using Xunit;

#nullable enable

namespace Wasm.Build.Tests;

public class DownloadThenInitTests : WasmTemplateTestsBase
{
    public DownloadThenInitTests(ITestOutputHelper output, SharedBuildPerTestClassFixture buildContext)
        : base(output, buildContext)
    {
    }

    [Theory]
    [InlineData(Configuration.Debug)]
    [InlineData(Configuration.Release)]
    public async Task NoResourcesReFetchedAfterDownloadFinished(Configuration config)
    {
        ProjectInfo info = CopyTestAsset(config, aot: false, TestAsset.WasmBasicTestApp, "DownloadThenInitTests");
        BuildProject(info, config);
        BrowserRunOptions options = new(config, TestScenario: "DownloadThenInit");
        RunResult result = await RunForBuildWithDotnetRun(options);
        var resultTestOutput = result.TestOutput.ToList();
        int index = resultTestOutput.FindIndex(s => s.Contains("download finished"));
        Assert.True(index > 0); // number of fetched resources cannot be 0

        // Verify onConfigLoaded was called during download()
        Assert.Contains(resultTestOutput, s => s.Contains("onConfigLoaded was called during download"));

        // Verify resources were actually fetched during download
        var fetchesDuringDownload = resultTestOutput.Take(index + 1).Where(s => s.StartsWith("fetching")).ToList();
        Assert.True(fetchesDuringDownload.Count > 0, "Expected resources to be fetched during download()");

        // Verify no resources were re-fetched during create()
        var afterDownload = resultTestOutput.Skip(index + 1).Where(s => s.StartsWith("fetching")).ToList();
        if (afterDownload.Count > 0)
        {
            var duringDownload = resultTestOutput.Take(index + 1).Where(s => s.StartsWith("fetching")).ToList();
            var reFetchedResources = afterDownload.Intersect(duringDownload).ToList();
            if (reFetchedResources.Any())
                Assert.Fail($"Resources should not be fetched twice. Re-fetched on init: {string.Join(", ", reFetchedResources)}");
        }

        // Verify create() completed successfully
        Assert.Contains(resultTestOutput, s => s.Contains("create finished"));
    }

    [Theory]
    [InlineData(Configuration.Debug)]
    [InlineData(Configuration.Release)]
    public async Task HttpCacheOnlyThenCreateWorks(Configuration config)
    {
        ProjectInfo info = CopyTestAsset(config, aot: false, TestAsset.WasmBasicTestApp, "DownloadThenInitHttpCacheOnly");
        BuildProject(info, config);
        BrowserRunOptions options = new(config, TestScenario: "DownloadThenInitHttpCacheOnly");
        RunResult result = await RunForBuildWithDotnetRun(options);
        var resultTestOutput = result.TestOutput.ToList();
        int index = resultTestOutput.FindIndex(s => s.Contains("download finished"));
        Assert.True(index > 0);

        // Verify loadBootResource was called during download(true)
        Assert.Contains(resultTestOutput, s => s.Contains("loadBootResource was called"));

        // Verify onConfigLoaded was called during download(true) — config init runs before prefetch
        Assert.Contains(resultTestOutput, s => s.Contains("onConfigLoaded was called during download"));

        // Verify prefetch requests happened during download
        var fetchesDuringDownload = resultTestOutput.Take(index + 1).Where(s => s.StartsWith("fetching")).ToList();
        Assert.True(fetchesDuringDownload.Count > 0, "Expected prefetch requests during download(true)");

        // Verify resource fetches happened during create() (httpCacheOnly doesn't load into memory)
        var fetchesAfterDownload = resultTestOutput.Skip(index + 1).Where(s => s.StartsWith("fetching")).ToList();
        Assert.True(fetchesAfterDownload.Count > 0, "Expected resource fetches during create() after httpCacheOnly download");

        // Verify create() completed successfully
        Assert.Contains(resultTestOutput, s => s.Contains("create finished"));
    }

    [Fact]
    [TestCategory("no-workload")]
    public async Task AuxiliaryModulesActivateAfterDownloadThenCreate()
    {
        Configuration config = Configuration.Release;
        string profile = Path.Combine(BuildEnvironment.TestDataPath, "DotNet_Blazor_Wasm.mibc");
        Assert.True(File.Exists(profile), $"Missing test profile '{profile}'.");
        ProjectInfo info = CopyTestAsset(config, aot: false, TestAsset.WasmBasicTestApp, "download_auxiliary",
            extraProperties: $"""
                <PublishReadyToRun>true</PublishReadyToRun>
                <PublishTrimmed>false</PublishTrimmed>
                <PublishReadyToRunCrossgen2ExtraArgs>$(PublishReadyToRunCrossgen2ExtraArgs);--auxiliary-modules;--mibc:{profile}</PublishReadyToRunCrossgen2ExtraArgs>
                """);
        UpdateFile(Path.Combine("wwwroot", "main.js"), """
            import { dotnet } from "./_framework/dotnet.js";

            let createStarted = false;
            let failingAuxiliary;
            let allowAuxiliaryDownloads;
            const failure = new URL(location.href).searchParams.get("auxiliaryFailure");
            const finish = new Promise(resolve => globalThis.finishAuxiliaryTest = resolve);
            const primaryReady = new Promise(resolve => allowAuxiliaryDownloads = resolve);
            dotnet.withConfig({ appendElementOnExit: true, exitOnUnhandledError: true, logExitCode: true, disableIntegrityCheck: false })
                .withDiagnosticTracing(true)
                .withConfigLoaded(config => {
                    const groups = Object.entries(config.resources.extensions ?? {})
                        .filter(([name]) => name.startsWith("r2rAuxiliary:"));
                    const count = groups.reduce((count, [, resources]) => count + Object.keys(resources).length, 0);
                    if (count === 0) throw new Error("No auxiliary modules were published");
                    failingAuxiliary = Object.keys(groups[0][1])[0];
                    if (failure === "integrity")
                        groups[0][1][failingAuxiliary] = "sha256-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";
                    console.log(`TestOutput -> auxiliary count=${count}`);
                })
                .withResourceLoader((type, name, url, integrity, behavior) => {
                    if (behavior === "webcil" && name.includes(".1.")) {
                        if (!createStarted) throw new Error("Auxiliary download started before create()");
                        console.log("TestOutput -> auxiliary download started");
                        if (failure === "missing" && name === failingAuxiliary)
                            return new Response(null, { status: 404, statusText: "Missing auxiliary test module" });
                        if (!failure)
                            return primaryReady.then(() => fetch(url, { integrity }));
                    }
                    return url;
                });
            await dotnet.download();
            console.log("TestOutput -> download finished");
            createStarted = true;
            const runtime = await dotnet.create();
            allowAuxiliaryDownloads();
            await finish;
            await runtime.runMainAndExit();
            """);
        PublishProject(info, config, new PublishOptions(UseCache: false, ExtraMSBuildArgs: ReadyToRunTests.GetR2RBuildArgs(config)));

        int expectedActivations = 0;
        int activations = 0;
        TaskCompletionSource allActivated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RunResult result = await RunForPublishWithWebServer(new BrowserRunOptions(config,
            OnConsoleMessage: (_, message) =>
            {
                const string CountPrefix = "TestOutput -> auxiliary count=";
                if (message.StartsWith(CountPrefix, StringComparison.Ordinal))
                    expectedActivations = int.Parse(message[CountPrefix.Length..]);
                if (message.Contains("Activated auxiliary module '", StringComparison.Ordinal) && ++activations == expectedActivations)
                    allActivated.TrySetResult();
            })
        {
            ExecuteAfterLoaded = async (_, page) =>
            {
                await allActivated.Task.WaitAsync(TimeSpan.FromSeconds(60));
                await page.EvaluateAsync("() => globalThis.finishAuxiliaryTest()");
            }
        });
        Assert.True(expectedActivations > 0);
        Assert.Equal(expectedActivations, activations);
        Assert.Contains("download finished", result.TestOutput);
        Assert.Equal(expectedActivations, result.TestOutput.Count(message => message == "auxiliary download started"));

        foreach (string failure in new[] { "missing", "integrity" })
        {
            RunResult failed = await RunForPublishWithWebServer(new BrowserRunOptions(config,
                ExpectedExitCode: 1,
                BrowserQueryString: new NameValueCollection { { "auxiliaryFailure", failure } }));
            Assert.Contains(failed.ConsoleOutput, message => message.Contains("Failed to activate auxiliary module '", StringComparison.Ordinal));
        }
    }
}
