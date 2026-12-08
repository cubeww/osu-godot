// Licensed under the MIT Licence.

using osu.Framework.Godot.Platform;
using osu.Framework.Input;
using osu.Framework.Input.Handlers;
using osu.Framework.Input.StateChanges;
using osu.Framework.Platform;
using osu.Framework.Statistics;
using osuTK;

namespace osu.Framework.Godot.Input
{
    /// <summary>
    /// Forwards OS stylus/pen pressure and absolute motion events exposed via Godot's <see cref="global::Godot.InputEventMouseMotion"/>.
    /// </summary>
    public sealed class GodotPenHandler : InputHandler
    {
        private static readonly GlobalStatistic<ulong> statistic_total_events = GlobalStatistics.Get<ulong>(StatisticGroupFor<GodotPenHandler>(), "Total events");

        private GodotWindow? window;

        public override string Description => "Godot Pen / Stylus";

        public override bool IsActive => window != null;

        public override bool Initialize(GameHost host)
        {
            if (!base.Initialize(host))
                return false;

            if (host.Window is not GodotWindow godotWindow)
                return false;

            window = godotWindow;

            Enabled.BindValueChanged(enabled =>
            {
                if (enabled.NewValue)
                {
                    window.PenMove += handlePenMove;
                    window.PenTouch += handlePenTouch;
                }
                else
                {
                    window.PenMove -= handlePenMove;
                    window.PenTouch -= handlePenTouch;
                }
            }, true);

            return true;
        }

        private void handlePenMove(Vector2 position, bool pressed)
        {
            enqueueInput(new MousePositionAbsoluteInputFromPen
            {
                DeviceType = TabletPenDeviceType.Indirect,
                Position = position
            });
        }

        private void handlePenTouch(bool pressed, Vector2 position)
        {
            enqueueInput(new MousePositionAbsoluteInputFromPen
            {
                DeviceType = TabletPenDeviceType.Indirect,
                Position = position
            });
            enqueueInput(new MouseButtonInputFromPen(pressed)
            {
                DeviceType = TabletPenDeviceType.Indirect
            });
        }

        private void enqueueInput(IInput input)
        {
            PendingInputs.Enqueue(input);
            FrameStatistics.Increment(StatisticsCounterType.TabletEvents);
            statistic_total_events.Value++;
        }
    }
}
