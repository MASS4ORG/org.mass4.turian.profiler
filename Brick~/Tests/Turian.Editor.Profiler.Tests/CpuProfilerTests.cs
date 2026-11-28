using Guinevere.Charts;

namespace Turian.Editor.Profiling.Tests;

/// <summary>Checks the CPU profiler from the Play transport through Studio's presentation and trace data.</summary>
public sealed class CpuProfilerTests
{
    /// <summary>The optional brick can resolve for a project and contributes no player assemblies.</summary>
    [Fact]
    public async Task ProfilerBrickCanBeInstalledWithoutShipping()
    {
        const string id = "org.mass4.turian.profiler";
        var root = Directory.CreateTempSubdirectory();
        var store = new PackageStore(Path.Combine(root.FullName, "store"));
        var hosts = new Dictionary<string, SemanticVersion> { ["turian"] = new(5, 2, 0) };
        try
        {
            var brick = Path.Combine(root.FullName, "profiler");
            var payload = Directory.CreateDirectory(Path.Combine(brick, "Brick~", "Precast", "studio"));
            File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "ProfilerBrick", "package.json"),
                Path.Combine(brick, "package.json"));
            CopyAssembly(typeof(CpuProfilerPlugin).Assembly);
            CopyAssembly(typeof(TimelineChart).Assembly);

            var studio = new StudioBricks(Path.Combine(root.FullName, "host"), hosts, store);
            studio.Add(id, $"file:{brick}");
            var package = Assert.Single(studio.Resolve());
            Assert.Equal(id, package.Id);
            Assert.True(package.Manifest.EditorOnly);
            Assert.Empty(BrickAssemblies.RuntimeAssemblies(package));
            Assert.Empty(BrickAssemblies.EditorAssemblies(package));
            var loaded = PackagedPlugins.Load(studio, NullLogger.Instance);
            Assert.Empty(loaded.Assemblies);
            Assert.True(package.Manifest.LivePlugin);

            var resolver = new PackageResolver(store, new PackageResolverOptions
            {
                Hosts = hosts,
                IncludeStudio = true,
                ReservedCategoryPrefixes = ["turian"],
            });
            var project = await resolver.ResolveAsync(studio.Root, TestContext.Current.CancellationToken);
            Assert.Equal(id, Assert.Single(project.Packages).Id);
            Assert.Empty(ProjectPackages.ProjectContent(project.Packages));
            Assert.Empty(BuildProfiles.ShippingBricks(project.Packages, BuildTarget.Client));

            void CopyAssembly(Assembly assembly) =>
                File.Copy(assembly.Location, Path.Combine(payload.FullName, Path.GetFileName(assembly.Location)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    /// <summary>Enabling and removing the plugin updates the existing editor registries.</summary>
    [Fact]
    public void ProfilerPluginRegistersItsEditorServices()
    {
        using var provider = new ServiceCollection()
            .AddSingleton(static services => CreatePlayMode(services)).BuildServiceProvider();
        var panels = Substitute.For<IPanelRegistry>();
        var commands = Substitute.For<ICommandRegistry>();
        var menus = Substitute.For<IMenuRegistry>();
        var context = new LivePluginContext(provider, panels, commands, menus)
        {
            DocumentKinds = Substitute.For<IDocumentKindRegistry>(),
        };
        using (new CpuProfilerPlugin().Activate(context))
        {
            panels.Received().Register(Arg.Is<PanelDescriptor>(static d =>
                d.Id == CpuProfilerPlugin.PanelId && !d.OpenByDefault));
        }
        panels.Received().Remove(CpuProfilerPlugin.PanelId);
        menus.Received().Remove(CpuProfilerPlugin.PanelId);
    }

    /// <summary>Play captures ticks and paused steps while stopped and idle paused ticks leave history unchanged.</summary>
    [Fact]
    public void RecordsOnlyFramesThatPlayActuallyRuns()
    {
        var capture = new StudioProfileCapture();
        using var services = new ServiceCollection().AddSingleton<IPlayFrameProfiler>(capture).BuildServiceProvider();
        var play = CreatePlayMode(services);
        try
        {
            Assert.True(play.Start());
            play.Tick(1d / 60);
            Assert.Empty(capture.Simulation.GetFrames());

            capture.IsRecording = true;
            play.Tick(1d / 60);
            play.Pause();
            play.Tick(1d / 60);
            Assert.Single(capture.Simulation.GetFrames());
            play.StepFrame();
            play.Stop();
            play.Tick(1d / 60);
            Assert.Collection(capture.Simulation.GetFrames(),
                static frame => Assert.Equal("Scene Tick", frame.Samples.Span[0].Name),
                static frame => Assert.Equal("Scene Step", frame.Samples.Span[0].Name));
            Assert.Empty(capture.Viewport.GetFrames());
        }
        finally
        {
            play.Stop();
        }
    }

    /// <summary>Play starts automatic recording once and a manual stop survives pause and resume.</summary>
    [Fact]
    public void RecordsAutomaticallyOnPlayAndStopsWithTheSession()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        var play = CreatePlayMode(services);
        using var capture = new StudioProfileCapture { AutoRecordOnPlay = true };
        capture.Attach(play);
        try
        {
            Assert.False(capture.IsRecording);
            Assert.True(play.Start());
            Assert.True(capture.IsRecording);
            play.Tick(1d / 60);
            Assert.Single(capture.Simulation.GetFrames());
            capture.IsRecording = false;
            play.Pause();
            play.Resume();
            Assert.False(capture.IsRecording);
            play.Stop();
            Assert.True(play.Start());
            Assert.True(capture.IsRecording);
            play.Stop();
            Assert.False(capture.IsRecording);
        }
        finally
        {
            play.Stop();
        }
    }

    /// <summary>Sub-millisecond frames fill the chart according to the visible peak.</summary>
    [Fact]
    public void HistoryFitsShortFramesWithoutChangingTheBudget()
    {
        var history = new CpuFrameHistory();
        history.Update([Frame(100, [])], CpuHistoryMetric.CpuTime);
        Assert.InRange(history.Maximum, float.Epsilon, 1f);
        Assert.Equal(history.Values[0], history.Maximum);
        Assert.InRange(history.Budget, 16f, 17f);
    }

    /// <summary>Self time subtracts only immediate children and sorting preserves ancestry.</summary>
    [Fact]
    public void HierarchySortsSiblingsAndComputesSelfTime()
    {
        var frame = Frame(100, [
            new("Tick", -1, 0, 100),
            new("Physics", 0, 0, 30),
            new("Contacts", 1, 5, 10),
            new("Update", 0, 40, 50),
        ]);
        var data = new CpuFrameAnalysis(frame);

        Assert.Equal(3, data.DepthCount);
        Assert.Equal(2, data.Depth(2));
        Assert.Equal(20, data.SelfTicks(0));
        Assert.Equal(20, data.SelfTicks(1));
        var tree = new CpuCallTree(data, aggregate: false);
        Assert.Equal([0, 3, 1, 2], tree.Sort(CpuProfileSort.Total, descending: true));
        Assert.Equal([0, 1, 2, 3], tree.Sort(CpuProfileSort.Name, descending: false));
    }

    /// <summary>Repeated calls merge by ancestry, retain the slowest instance and filter with their parent path.</summary>
    [Fact]
    public void GroupsCallsByPathAndFiltersWithTheirAncestors()
    {
        var frame = Frame(150, [
            new("Tick", -1, 0, 150, 1000),
            new("Fixed", 0, 0, 30, 140),
            new("Physics", 1, 0, 25, 100),
            new("Fixed", 0, 30, 50, 300),
            new("Physics", 3, 30, 40, 120),
            new("Update", 0, 90, 40, 500),
            new("Physics", 5, 100, 10, 50),
        ], hasMarkerAllocations: true);
        var tree = new CpuCallTree(new CpuFrameAnalysis(frame), aggregate: true);

        var fixedRow = tree.RowForSample(1);
        Assert.Equal(fixedRow, tree.RowForSample(3));
        Assert.Equal(new CpuCallRow("Fixed", 0, 1, 2, 80, 15, 3, 440, 220), tree[fixedRow]);
        var fixedPhysics = tree.RowForSample(2);
        Assert.Equal(fixedPhysics, tree.RowForSample(4));
        Assert.NotEqual(fixedPhysics, tree.RowForSample(6));
        Assert.Equal(new CpuCallRow("Physics", fixedRow, 2, 2, 65, 65, 4, 220, 220), tree[fixedPhysics]);
        Assert.Equal([0, fixedRow], tree.Sort(CpuProfileSort.Calls, true, "fIxEd"));
        Assert.Equal([0, 1, 2, 3, 4], tree.Sort(CpuProfileSort.Calls, true, "phys"));
        Assert.Equal([0, 3, 4, 1, 2], tree.Sort(CpuProfileSort.SelfAllocated, true));
        Assert.Empty(tree.Sort(CpuProfileSort.Self, true, "missing"));
    }

    /// <summary>Frame and timeline hit tests share the drawn bounds and clip at the edges.</summary>
    [Fact]
    public void ChartsHitTheExpectedBarAndLane()
    {
        var area = new Rect(10, 20, 100, 30);
        var band = new BarBand(area, 10);
        var plot = new TimelinePlot(area, new ChartRange(2, 10), 15);
        TimelineSpan[] spans = [new(1, 8, 0, default), new(4, 12, 1, default)];

        Assert.Equal(0, band.HitTest(new Vector2(10, 20)));
        Assert.Equal(9, band.HitTest(new Vector2(109, 30)));
        Assert.Equal(-1, band.HitTest(new Vector2(110, 30)));
        Assert.Equal(0, TimelineChart.HitTest(plot, spans, new Vector2(10, 21)));
        Assert.Equal(1, TimelineChart.HitTest(plot, spans, new Vector2(109, 40)));
        Assert.Equal(-1, TimelineChart.HitTest(plot, spans, new Vector2(11, 40)));
    }

    /// <summary>Timeline rulers keep round ticks within range at both full and zoomed frame scales.</summary>
    [Fact]
    public void TimeRulerAdaptsToWidthAndVisibleRange()
    {
        Span<double> ticks = stackalloc double[8];
        var count = ProfilerPanel.TimeTicks(new ChartRange(0, 16), 300, 70, ticks);
        Assert.Equal([0d, 5d, 10d, 15d], ticks[..count].ToArray());
        count = ProfilerPanel.TimeTicks(new ChartRange(0.023, 0.032), 300, 70, ticks);
        Assert.Equal(2, count);
        Assert.Equal(0.025, ticks[0], precision: 6);
        Assert.Equal(0.030, ticks[1], precision: 6);
        Assert.Equal(0, ProfilerPanel.TimeTicks(new ChartRange(0, double.PositiveInfinity), 300, 70, ticks));
    }

    /// <summary>History uses the selected units and finds the relevant frame when peaks differ.</summary>
    [Fact]
    public void HistoryUsesTheSelectedCounters()
    {
        CpuProfileFrame[] frames =
        [
            new(1, 0, Stopwatch.Frequency / 25, 0, 0, 1024, 0, 0, 0, 0, []),
            new(2, 0, Stopwatch.Frequency / 60, 0, 0, 8192, 0, 0, 0, 0, [], processAllocatedBytesEstimate: 8192),
            new(3, 0, Stopwatch.Frequency / 60, 0, 0, 4096, 0, 0, 0, 0, [], processAllocatedBytesEstimate: 65536),
            new(4, 0, Stopwatch.Frequency / 60, 0, 0, 512, 0, 0, 0, 0, [], gcPause: TimeSpan.FromMilliseconds(5)),
        ];
        var history = new CpuFrameHistory();
        history.Update(frames, CpuHistoryMetric.CpuTime);
        Assert.Equal(0, history.PeakIndex);
        Assert.Equal("ms", history.Unit);
        Assert.True(float.IsFinite(history.Budget));
        history.Update(frames, CpuHistoryMetric.ThreadAllocated);
        Assert.Equal(1, history.PeakIndex);
        Assert.Equal("KiB", history.Unit);
        Assert.Equal(8f, history.Maximum);
        Assert.True(float.IsNaN(history.Budget));
        history.Update(frames, CpuHistoryMetric.ProcessAllocated);
        Assert.Equal(2, history.PeakIndex);
        Assert.Equal(64f, history.Values[2]);
        history.Update(frames, CpuHistoryMetric.GcPauses);
        Assert.Equal(3, history.PeakIndex);
        Assert.Equal("ms", history.Unit);
        Assert.Equal(5f, history.Maximum);
        history.Update([], CpuHistoryMetric.GcPauses);
        Assert.Equal(-1, history.PeakIndex);
        Assert.Empty(history.Values.ToArray());
    }

    /// <summary>Trace tracks retain their common time origin, parent indices and frame telemetry.</summary>
    [Fact]
    public void TracePreservesFrameAndMarkerMetadata()
    {
        var simulation = Frame(100, [new("Tick", -1, 0, 95, 60), new("Update", 0, 5, 70, 40)],
            hasMarkerAllocations: true, gcPause: TimeSpan.FromMilliseconds(0.5), processAllocated: 2048);
        var viewport = Frame(200, [new("Draw", -1, 20, 40)]);
        using var stream = new MemoryStream();
        CpuProfileTrace.Write(stream, [simulation], [viewport], TestContext.Current.CancellationToken,
            [new(125, 140, 0), new(165, 175, null)],
            simulationWork: [new(1, 0, "Load Asset", 110, 220, 260, 16)]);
        stream.Position = 0;
        using var trace = JsonDocument.Parse(stream);
        var root = trace.RootElement;
        Assert.Equal(1, root.GetProperty("otherData").GetProperty("turianCpuProfileVersion").GetInt32());
        var events = root.GetProperty("traceEvents").EnumerateArray().ToArray();
        var update = Assert.Single(events, static e => e.GetProperty("name").GetString() == "Update");
        var draw = Assert.Single(events, static e => e.GetProperty("name").GetString() == "Draw");
        Assert.Equal(0, update.GetProperty("args").GetProperty("parent").GetInt32());
        Assert.Equal(40, update.GetProperty("args").GetProperty("threadAllocatedBytes").GetInt64());
        Assert.False(draw.GetProperty("args").TryGetProperty("threadAllocatedBytes", out _));
        var simulationArgs = events[1].GetProperty("args");
        Assert.Equal(2048, simulationArgs.GetProperty("processAllocatedBytesEstimate").GetInt64());
        Assert.True(simulationArgs.GetProperty("hasMarkerAllocations").GetBoolean());
        Assert.Equal(500, simulationArgs.GetProperty("processGcPauseMicroseconds").GetDouble(), precision: 3);
        Assert.Equal(2, draw.GetProperty("tid").GetInt32());
        Assert.Equal(120 * (1_000_000d / Stopwatch.Frequency), draw.GetProperty("ts").GetDouble(), precision: 8);
        Assert.Equal(123, events[1].GetProperty("args").GetProperty("threadAllocatedBytes").GetInt64());
        var pauses = events.Where(static entry => entry.TryGetProperty("cat", out var category)
            && category.GetString() == "dotnet.gc").ToArray();
        Assert.Equal(2, pauses.Length);
        Assert.Equal(3, pauses[0].GetProperty("tid").GetInt32());
        Assert.Equal(0, pauses[0].GetProperty("args").GetProperty("generation").GetInt32());
        Assert.Equal(25, pauses[0].GetProperty("args").GetProperty("startTicks").GetInt64());
        Assert.False(pauses[1].GetProperty("args").TryGetProperty("generation", out _));
        var worker = Assert.Single(events, static e => e.GetProperty("name").GetString() == "Load Asset");
        Assert.Equal("turian.worker", worker.GetProperty("cat").GetString());
        Assert.Equal(19, worker.GetProperty("tid").GetInt32());
        var origin = worker.GetProperty("args");
        Assert.Equal(1, origin.GetProperty("sourceTrack").GetInt32());
        Assert.Equal(1, origin.GetProperty("sourceFrame").GetInt64());
        Assert.Equal(0, origin.GetProperty("sourceSample").GetInt32());
        Assert.Equal(110, origin.GetProperty("queueTicks").GetInt64());
    }

    /// <summary>Saving creates a complete trace, preserves an existing file, and cleans up temporary copies.</summary>
    [Fact]
    public void SavesTraceWithoutReplacingAnExistingFile()
    {
        var directory = Directory.CreateTempSubdirectory("turian-cpu-trace-");
        try
        {
            var path = Path.Combine(directory.FullName, "capture.json");
            var frames = new[] { Frame(100, [new("Update", -1, 0, 80)]) };
            var ct = TestContext.Current.CancellationToken;
            CpuProfileTrace.Save(path, frames, [], ct);
            var original = File.ReadAllText(path);
            using var trace = JsonDocument.Parse(original);
            Assert.NotEmpty(trace.RootElement.GetProperty("traceEvents").EnumerateArray());

            Assert.Throws<IOException>(() => CpuProfileTrace.Save(path, [], frames, ct));
            Assert.Equal(original, File.ReadAllText(path));
            Assert.Equal(path, Assert.Single(Directory.EnumerateFiles(directory.FullName)));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>History, simultaneous frame views and section controls remain interactive in both GUI passes.</summary>
    [Fact]
    public void PanelSelectsAFrameAndShowsTimelineAndCallTree()
    {
        var capture = new StudioProfileCapture { IsRecording = true, TrackMarkerAllocations = true };
        using var services = new ServiceCollection().AddSingleton<IPlayFrameProfiler>(capture).BuildServiceProvider();
        var play = CreatePlayMode(services);
        try
        {
            Assert.True(play.Start());
            play.Tick(1d / 60);
            var recorded = Assert.Single(capture.Simulation.GetFrames());
            var work = capture.Simulation.Work.Schedule(recorded.Number, 0, "Load Asset");
            Assert.True(capture.Simulation.Work.TryBegin(work));
            capture.Simulation.Work.Complete(work);
            capture.IsRecording = false;
            var panel = new ProfilerPanel(capture, play, Substitute.For<IEditorSaveDialog>(), new SettingsService(),
                new BackgroundTaskRunner(new BackgroundTaskManager(), NullLogger.Instance), NullLogger.Instance);
            var input = Substitute.For<IInputHandler>();
            input.MousePosition.Returns(new Vector2(-1));
            input.GetTypedCharacters().Returns(string.Empty);
            var gui = new Gui { Input = input };
            using var surface = SKSurface.Create(new SKImageInfo(1000, 600));
            var font = Font.FromFamilyName("sans-serif", 14);
            Frame();
            Frame();
            capture.GcPauses.Suspend(recorded.StartTimestamp, 1);
            capture.GcPauses.CollectionStarted(recorded.StartTimestamp, 1, 0);
            capture.GcPauses.Restarted(recorded.StartTimestamp + recorded.DurationTicks + 100);
            Frame();
            var gcLabels = Assert.IsType<string[]>(typeof(ProfilerPanel)
                .GetField("gcLabels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Assert.Equal("GC Gen 0", Assert.Single(gcLabels));
            var gcSummary = Assert.IsType<GcPauseSummary>(typeof(ProfilerPanel)
                .GetField("gcSummary", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Assert.Equal(recorded.DurationTicks, gcSummary.Gen0);
            var gcSpans = Assert.IsType<TimelineSpan[]>(typeof(ProfilerPanel)
                .GetField("gcSpans", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Assert.Equal(CpuFrameAnalysis.Milliseconds(recorded.DurationTicks), Assert.Single(gcSpans).End);
            var workLabels = Assert.IsType<string[]>(typeof(ProfilerPanel)
                .GetField("workLabels", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Assert.StartsWith("Load Asset", Assert.Single(workLabels));
            Click("profiler/history");
            Assert.Equal(capture.Simulation.GetFrames()[0], typeof(ProfilerPanel)
                .GetField("pinnedFrame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Click("profiler/history/metric/button");
            Click("profiler/history/metric/list/4");
            Assert.Equal(CpuHistoryMetric.ManagedHeap, typeof(ProfilerPanel)
                .GetField("historyMetric", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(panel));
            Assert.Contains(Walk(gui.RootNode!), static node => node.Id == "profiler/timeline-chart");
            Assert.Contains(Walk(gui.RootNode!), static node => node.Id == "profiler/sort/SelfAllocated");
            Assert.Contains(Walk(gui.RootNode!), static node => node.Id == "profiler/tree-scroll");
            Click("profiler/group-calls");
            Click("profiler/call/0");
            Click("profiler/reveal-marker");
            Assert.Contains(Walk(gui.RootNode!), static node => node.Id == "profiler/timeline-chart");
            Click("gaya.turian.profiler/tabMenu");
            Click("profiler/show-timeline");
            Assert.DoesNotContain(Walk(gui.RootNode!), static node => node.Id == "profiler/timeline-chart");
            Assert.Contains(Walk(gui.RootNode!), static node => node.Id == "profiler/tree-scroll");
            Click("profiler/show-gpu");
            Click("profiler/gpu");
            Assert.True(capture.Viewport.TrackGpu);
            Assert.False(capture.Simulation.TrackGpu);
            Click("profiler/show-timeline");
            input.MousePosition.Returns(new Vector2(900, 15));
            input.IsMouseButtonPressed(GMouseButton.Left).Returns(true);
            Frame();
            input.IsMouseButtonPressed(GMouseButton.Left).Returns(false);
            Frame();
            capture.IsRecording = true;
            long submissionId;
            using (capture.BeginFrame(PlayFrameSource.Viewport))
            {
                var gpu = Profiler.BeginGpuSubmission();
                Assert.True(gpu.IsActive);
                gpu.Complete(GpuSubmissionStatus.Complete, new GpuPassTiming[] { new("Scene", 0, 1) },
                    new GpuMemoryCounter[] { new("Attachments", 1024) });
                submissionId = gpu.SubmissionId;
            }
            capture.IsRecording = false;
            Click("profiler/source/button");
            Click("profiler/source/list/1");
            Assert.Contains(Walk(gui.RootNode!), node => node.Id == $"profiler/gpu-chart/{submissionId}");


            void Frame()
            {
                gui.SetStage(Pass.Pass1Build);
                gui.BeginFrame(surface.Canvas, font, font);
                Draw();
                gui.CalculateLayout();
                gui.SetStage(Pass.Pass2Render);
                Draw();
                gui.Render();
                gui.EndFrame();
            }

            void Draw()
            {
                using (gui.Node(-1, 24).ExpandWidth().Enter())
                {
                    panel.RenderHeader(gui, new(CpuProfilerPlugin.PanelId, "Profiler", default, true, services));
                }
                panel.Render(gui);
            }

            void Click(string id)
            {
                var node = Assert.Single(Walk(gui.RootNode!), node => node.Id == id);
                input.MousePosition.Returns(node.Rect.Center);
                Frame();
                input.IsMouseButtonPressed(GMouseButton.Left).Returns(true);
                input.IsMouseButtonDown(GMouseButton.Left).Returns(true);
                Frame();
                input.IsMouseButtonPressed(GMouseButton.Left).Returns(false);
                input.IsMouseButtonDown(GMouseButton.Left).Returns(false);
                Frame();
                Frame();
            }
        }
        finally
        {
            play.Stop();
        }
    }

    static IEnumerable<LayoutNode> Walk(LayoutNode node) => new[] { node }.Concat(node.Children.SelectMany(Walk));

    static CpuProfileFrame Frame(long start, CpuProfileSample[] samples, bool hasMarkerAllocations = false,
        TimeSpan gcPause = default, long processAllocated = 0) =>
        new(1, start, 100, 0, 0, 123, 456, 1, 0, 0, samples, hasMarkerAllocations, gcPause, processAllocated);

    static PlayModeService CreatePlayMode(IServiceProvider services)
    {
        var host = Substitute.For<IPlaySceneHost>();
        host.CurrentSceneRoot.Returns(new Node { Name = "Profile Scene" });
        return new PlayModeService(host, new AssetDatabase(), services, NullLogger.Instance);
    }
}
