// Licensed under the MIT Licence.

using System;
using System.Drawing;
using Godot;
using osu.Framework.Platform;

namespace osu.Framework.Godot.Platform
{
    internal sealed class GodotGraphicsSurface : IGraphicsSurface
    {
        private readonly GodotWindow window;

        public GodotGraphicsSurface(GodotWindow window)
        {
            this.window = window;
        }

        public IntPtr WindowHandle
        {
            get
            {
                long handle = DisplayServer.WindowGetNativeHandle(DisplayServer.HandleType.WindowHandle);
                return new IntPtr(handle);
            }
        }

        // Report Vulkan surface semantics so GameHost bypasses legacy OpenGL glFinish waits.
        public GraphicsSurfaceType Type => GraphicsSurfaceType.Vulkan;

        public void Initialise()
        {
        }

        public Size GetDrawableSize() => window.ClientSize;
    }
}
