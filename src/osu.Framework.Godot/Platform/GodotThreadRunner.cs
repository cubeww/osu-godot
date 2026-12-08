// Licensed under the MIT Licence.

using System;
using osu.Framework.Development;
using osu.Framework.Platform;
using osu.Framework.Threading;

namespace osu.Framework.Godot.Platform
{
    /// <summary>
    /// Pins <see cref="DrawThread"/> to Godot's Main/Render thread (mirroring <see cref="InputThread"/>)
    /// so all <see cref="global::Godot.RenderingDevice"/> operations satisfy <c>ERR_RENDER_THREAD_GUARD</c>,
    /// while <see cref="AudioThread"/> and <see cref="UpdateThread"/> still run at up to 1000 Hz on dedicated background OS threads.
    /// </summary>
    public sealed class GodotDrawThread : DrawThread
    {
        public GodotDrawThread(Action onNewFrame, GameHost host)
            : base(onNewFrame, host)
        {
        }

        protected override void PrepareForWork()
        {
            // Initialize inline on Godot's main/render thread without spawning a conflicting background render thread.
            Initialize(withThrottling: false);
        }
    }

    /// <summary>
    /// Drives <see cref="GameHost"/> threads inside Godot's <c>SceneTree._Process</c>:
    /// - In <see cref="ExecutionMode.SingleThread"/>: ticks Input -> Audio -> Update -> Draw sequentially on Godot's main thread without sleep-throttling.
    /// - In <see cref="ExecutionMode.MultiThreaded"/>: lets <see cref="AudioThread"/> and <see cref="UpdateThread"/> run concurrently at up to 1000 Hz on dedicated threads,
    ///   while ticking <see cref="InputThread"/> and <see cref="GodotDrawThread"/> inline on Godot's main/render thread.
    /// </summary>
    public sealed class GodotThreadRunner : ThreadRunner
    {
        private readonly InputThread inputThread;
        private GodotDrawThread? drawThread;

        public GodotThreadRunner(InputThread mainThread)
            : base(mainThread)
        {
            inputThread = mainThread;
        }

        public void AttachDrawThread(GodotDrawThread thread)
        {
            drawThread = thread;
        }

        public override void RunMainLoop()
        {
            // Godot's VSync or Engine.MaxFps paces the main thread; never sleep-throttle main-thread GameThreads.
            inputThread.Clock.Throttling = false;
            if (drawThread != null)
                drawThread.Clock.Throttling = false;

            base.RunMainLoop();

            if (ThreadSafety.ExecutionMode == ExecutionMode.MultiThreaded && drawThread != null && drawThread.Running)
            {
                drawThread.Clock.Throttling = false;
                drawThread.RunSingleFrame();
                ThreadSafety.ResetAllForCurrentThread();
            }
        }
    }
}
