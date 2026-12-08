// Licensed under the MIT Licence.

using Godot;
using osu.Framework.Platform;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLaborsImage = SixLabors.ImageSharp.Image;

namespace osu.Framework.Godot.Platform
{
    public sealed class GodotClipboard : Clipboard
    {
        public override string? GetText()
        {
            return DisplayServer.ClipboardGet();
        }

        public override void SetText(string text)
        {
            DisplayServer.ClipboardSet(text ?? string.Empty);
        }

        public override Image<TPixel>? GetImage<TPixel>()
        {
            if (!DisplayServer.ClipboardHasImage())
                return null;

            using var gdImage = DisplayServer.ClipboardGetImage();
            if (gdImage == null || gdImage.IsEmpty())
                return null;

            if (gdImage.GetFormat() != global::Godot.Image.Format.Rgba8)
                gdImage.Convert(global::Godot.Image.Format.Rgba8);

            byte[] rawBytes = gdImage.GetData();
            int width = gdImage.GetWidth();
            int height = gdImage.GetHeight();

            if (rawBytes.Length < width * height * 4)
                return null;

            using var rgbaImage = SixLaborsImage.LoadPixelData<Rgba32>(rawBytes, width, height);
            return rgbaImage.CloneAs<TPixel>();
        }

        public override bool SetImage(SixLaborsImage image)
        {
            // Godot 4.7 DisplayServer exposes text clipboard writes and image clipboard reads.
            return false;
        }
    }
}
