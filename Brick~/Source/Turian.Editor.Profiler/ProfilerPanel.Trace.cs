namespace Turian.Editor.Profiling;

sealed partial class ProfilerPanel
{
    void SaveTrace()
    {
        if (showPlayer)
        {
            SavePlayerTrace();
            return;
        }
        var simulation = capture.Simulation.GetFrames();
        var viewport = capture.Viewport.GetFrames();
        if (pinnedFrame is { } pinned)
        {
            if (showViewport && Array.IndexOf(viewport, pinned) < 0)
            {
                viewport = [pinned, .. viewport];
            }
            else if (!showViewport && Array.IndexOf(simulation, pinned) < 0)
            {
                simulation = [pinned, .. simulation];
            }
        }
        if (simulation.Length + viewport.Length == 0)
        {
            return;
        }
        var start = Math.Min(simulation.FirstOrDefault()?.StartTimestamp ?? long.MaxValue,
            viewport.FirstOrDefault()?.StartTimestamp ?? long.MaxValue);
        var end = Math.Max(FrameEnd(simulation.LastOrDefault()), FrameEnd(viewport.LastOrDefault()));
        var gcPauses = capture.GcPauses.Snapshot(start, end);
        var simulationWork = ExportWork(capture.Simulation.Work, simulation);
        var viewportWork = ExportWork(capture.Viewport.Work, viewport);
        var gpuFrames = viewport.Select(static frame => frame.Number).ToHashSet();
        var gpuSubmissions = capture.Viewport.Gpu.Snapshot()
            .Where(entry => gpuFrames.Contains(entry.FrameNumber)).ToArray();
        dialogs.SaveNewFile("Save CPU Trace", settings.Settings?.ProjectAbsoluteDir,
            $"turian-cpu-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json", path =>
            {
                if (path is not null)
                {
                    tasks.Run(new BackgroundTaskSpec { Label = "Save CPU Trace", Key = path }, (_, ct) =>
                    {
                        CpuProfileTrace.Save(path, simulation, viewport, ct, gcPauses, simulationWork, viewportWork,
                            gpuSubmissions);
                        logger.LogInformation("Saved CPU trace to {Path}", path);
                    });
                }
            });
    }

    void SavePlayerTrace()
    {
        var snapshot = player.GetSnapshot();
        var playerFrames = snapshot.Frames;
        if (snapshot.Session is null)
        {
            return;
        }
        if (inspectedPlayerSession?.Id == snapshot.Session.Id && pinnedFrame is { } pinned &&
            Array.IndexOf(playerFrames, pinned) < 0)
        {
            playerFrames = [pinned, .. playerFrames];
        }
        if (playerFrames.Length == 0)
        {
            return;
        }

        dialogs.SaveNewFile("Save Player Trace", settings.Settings?.ProjectAbsoluteDir,
            $"turian-player-{DateTime.UtcNow:yyyyMMdd-HHmmss}.json", path =>
            {
                if (path is not null)
                {
                    tasks.Run(new BackgroundTaskSpec { Label = "Save Player Trace", Key = path }, (_, ct) =>
                        CpuProfileTrace.Save(path, [], [], ct, playerFrames: playerFrames, playerSession: snapshot.Session,
                            playerDroppedFrames: snapshot.DroppedFrames));
                }
            });
    }

    static long FrameEnd(CpuProfileFrame? frame) => frame is null ? 0 : frame.StartTimestamp + frame.DurationTicks;
}
