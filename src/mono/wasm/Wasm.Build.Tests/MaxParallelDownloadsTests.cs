// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading.Tasks;
using Xunit.Abstractions;
using System.Text.RegularExpressions;
using Xunit;

#nullable enable

namespace Wasm.Build.Tests;

public class MaxParallelDownloadsTests : WasmTemplateTestsBase
{
    public MaxParallelDownloadsTests(ITestOutputHelper output, SharedBuildPerTestClassFixture buildContext)
        : base(output, buildContext)
    {
    }

    [Theory]
    [InlineData(Configuration.Release, "1")]
    [InlineData(Configuration.Release, "4")]
    public async Task NeverFetchMoreThanMaxAllowed(Configuration config, string maxParallelDownloads)
    {
        ProjectInfo info = CopyTestAsset(config, false, TestAsset.WasmBasicTestApp, "MaxParallelDownloadsTests");
        BuildProject(info, config);
        RunResult result = await RunForBuildWithDotnetRun(new BrowserRunOptions(
            config,
            TestScenario: "MaxParallelDownloads",
            BrowserQueryString: new NameValueCollection { {"maxParallelDownloads", maxParallelDownloads } }
        ));

        var resultTestOutput = result.TestOutput.ToList();
        var regex = new Regex(@"Active downloads: (\d+)");
        foreach (var line in resultTestOutput)
        {
            var match = regex.Match(line);
            if (match.Success)
            {
                int activeDownloads = int.Parse(match.Groups[1].Value);
                Assert.True(activeDownloads <= int.Parse(maxParallelDownloads), $"Active downloads exceeded the limit: {activeDownloads} > {maxParallelDownloads}");
            }
        }

    }

    [Theory]
    [InlineData("success")]
    [InlineData("stalled")]
    [InlineData("missing")]
    [InlineData("integrity")]
    [TestCategory("coreclr")]
    [TestCategory("no-workload")]
    public async Task WebcilReleasesSlotBeforeNativeMemory(string mode)
    {
        Configuration config = Configuration.Release;
        ProjectInfo info = CopyTestAsset(config, aot: false, TestAsset.WasmBasicTestApp, "WebcilDownloadSlots",
            extraProperties: """
                <PublishReadyToRun>true</PublishReadyToRun>
                <PublishReadyToRunComposite>false</PublishReadyToRunComposite>
                <PublishTrimmed>false</PublishTrimmed>
                <WasmPreloadAssets>false</WasmPreloadAssets>
                """);
        PublishProject(info, config, new PublishOptions(ExtraMSBuildArgs: $"{GetR2RBuildArgs(config)} -p:WasmEnableIntegrityCheck=true"));
        bool expectSuccess = mode is "success" or "stalled";
        RunResult result = await RunForPublishWithWebServer(new BrowserRunOptions(
            config,
            TestScenario: "WebcilDownloadSlots",
            BrowserQueryString: new NameValueCollection { { "mode", mode } },
            DetectRuntimeFailures: expectSuccess,
            ExpectedExitCode: expectSuccess ? 0 : 1
        ));

        Assert.Contains(result.TestOutput, message => message.StartsWith("R2R downloads before native memory: ", StringComparison.Ordinal));
        Assert.Equal(mode is "stalled", result.TestOutput.Contains("Stalled Webcil retained its download slot"));
        Assert.Equal(mode is "integrity", result.TestOutput.Contains("Injected invalid Webcil integrity"));
        if (mode is "missing")
            Assert.Contains(result.ConsoleOutput, message => message.Contains("Missing Webcil test module", StringComparison.Ordinal));
        if (mode is "integrity")
            Assert.Contains(result.ConsoleOutput, message => message.Contains("Failed to fetch", StringComparison.Ordinal));
        Assert.DoesNotContain(result.ConsoleOutput, message => message.Contains("Asset is not in progress in finishThrottling", StringComparison.Ordinal));
    }
}
