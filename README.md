# Turian CPU Profiler

The CPU Profiler is an optional Studio brick. It provides frame history, a timeline, a call tree and Chrome trace export for in-process Play Mode.

## Screenshots

![Profiler panel recording Play Mode: frame history, timeline and call tree](Brick~/Presentation/screenshot-1.png)
![Stopped recording: aggregated frame history with a selected frame](Brick~/Presentation/screenshot-2.png)

To capture an exported desktop player, enable **Development** in its build profile. The **Player** source connects to that player over loopback. Set `TURIAN_PROFILE_PORT` and `TURIAN_PROFILE_TOKEN` in both Studio and the player environment, using the same port and a 32–128 character token. Forward the player's port to Studio when the processes are on separate hosts. In the Profiler panel, choose **Player**, then **Connect Player**; pause or disconnect at any time. The player endpoint is read-only, returns bounded CPU batches, and is available only in Development builds configured to allow player profiling. **Save Trace…** saves the player data as a separate trace with its device, process, build, clock, capabilities and session identity.

Build the brick from this repository root and launch Studio from the sibling Turian checkout. The Studio host must use Guinevere 7 and include the CPU marker and Play frame APIs introduced by #85. Set `-p:TurianDir=/path/to/Turian/` for a different checkout layout.

```sh
dotnet build 'Brick~/Source/Turian.Editor.Profiler/Turian.Editor.Profiler.csproj' -p:NoLocalPackages=true -p:BuildProfilerPrecast=true -m:1
dotnet run --project ../../Turian/Turian/Editor/CLI -p:NoLocalPackages=true -- brick add org.mass4.turian.profiler "file:$PWD" --studio
```

In the **Bricks** panel, choose **Project** to enable the profiler for the open project or **Studio** to enable it across projects. Add the built brick using **+ → Add from folder…**, then open **Project → Profiler**. To start recording automatically, enable **Auto-record on Play** in the profiler tab’s **…** menu. **Game Loop** captures Play Mode scene ticks and paused single-frame steps. The Game Viewport source captures CPU and readback work while the Game tab is visible. Use **Stop Recording** to freeze capture, then select a frame or choose **Slowest Frame**.

Enable **Track Allocations** before recording a frame to attribute captured-thread allocations to individual markers. The call tree shows inclusive and self bytes. The frame summary also reports the estimated allocation delta across the process and the delta of the process-wide GC pause counter. Switch the history between CPU time, thread allocations, estimated process allocations, estimated live managed heap, and GC pauses. Use **Peak Frame** to inspect the maximum of the selected memory metric.

Enable **Track GC Events** for timestamped process-wide suspension windows. The selected frame shows its overlapping suspensions on the timeline and totals that time by GC generation, with ambiguous or missing attribution shown as **Unassigned**. Saved traces include the full suspension windows. Runtime events arrive asynchronously, so the cumulative pause counter can include pauses whose individual events are still pending or were lost at the capture boundary.

When Play schedules an asset load, the originating frame shows the completed operation on its managed worker lane, even when the work finishes later. Selecting its bar shows the scheduling marker, queue delay, and run duration. Work is retained separately from the frame samples, and stopping recording discards unfinished operations.

Enable **Track GPU** while recording, keep the Game panel visible, and select a **Game Viewport** frame, then open **GPU**. Vulkan reports GPU preparation, the scene render pass, and the readback copy on the submission's own clock. The CPU timeline separately shows time spent waiting for GPU readback. Graphics memory shows the tracked Vulkan engine buffers, this viewport's attachments and readback buffer, and estimated cached texture payload across devices. These categories cover a subset of graphics allocations. Trace export includes GPU submissions with their CPU frame IDs and submission-relative times.

The `--studio` installation applies to all projects in the current Studio profile. When syncing checkouts to a second machine, run the install command there so its Studio profile points to the local brick path. The Project tab can save it as an editor-only dependency for that project. Exports exclude it in both cases. The build places the plugin and Guinevere.Charts assemblies in `Brick~/Precast/studio` for Studio to load. The **Bricks** panel can remove it from the scope where it was added.

For a custom engine build used exclusively by players, build Engine.Core and its Vulkan renderer with `-p:TurianCpuMarkers=false` to strip the built-in marker sites and disable collector attachment. The standard engine binaries retain idle marker hooks for Studio compatibility.
