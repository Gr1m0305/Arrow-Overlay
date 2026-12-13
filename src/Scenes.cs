using System;
using System.Drawing;

namespace ArrowOverlay
{
    // What the overlay shows: the line, or a dot while choosing point 1.
    internal static class Scenes
    {
        // The line through a and b, run past both edges of clip (its monitor) and hidden outside it.
        // If a and b coincide there's no direction yet, so a dot marks a instead.
        public static void Line(OverlayWindow overlay, Rectangle clip, PointF a, PointF b, Color colour, float width,
            byte opacity)
        {
            float dx = b.X - a.X;
            float dy = b.Y - a.Y;
            float length = (float)Math.Sqrt(dx * dx + dy * dy);
            bool isLine = length >= 1f;
            float dotRadius = DotRadius(width);

            // a can be off clip once the view has panned, so reach from a past clip's far side.
            PointF start = a, end = a;
            if (isLine)
            {
                double toCentreX = clip.X + clip.Width / 2.0 - a.X;
                double toCentreY = clip.Y + clip.Height / 2.0 - a.Y;
                float reach = (float)(Math.Sqrt(toCentreX * toCentreX + toCentreY * toCentreY)
                    + Math.Sqrt((double)clip.Width * clip.Width + (double)clip.Height * clip.Height) / 2) + width;
                start = new PointF(a.X - dx / length * reach, a.Y - dy / length * reach);
                end = new PointF(a.X + dx / length * reach, a.Y + dy / length * reach);
            }

            RectangleF area = RectangleF.Union(Around(start, width), Around(end, width));
            area = RectangleF.Union(area, Around(a, dotRadius));

            overlay.Draw(Bounds(area, clip), opacity, g =>
            {
                using (var pen = new Pen(colour, width))
                using (var brush = new SolidBrush(colour))
                {
                    if (isLine)
                        g.DrawLine(pen, start, end);
                    else
                        FillCircle(g, brush, a, dotRadius);
                }
            });
        }

        // A lone dot, shown while choosing point 1.
        public static void Dot(OverlayWindow overlay, Rectangle clip, PointF centre, Color colour, float width, byte opacity)
        {
            float radius = DotRadius(width);
            overlay.Draw(Bounds(Around(centre, radius), clip), opacity, g =>
            {
                using (var brush = new SolidBrush(colour))
                    FillCircle(g, brush, centre, radius);
            });
        }

        private static float DotRadius(float lineWidth)
        {
            return lineWidth * 1.5f + 2f;
        }

        // The pixels covering area, plus a little for anti-aliasing, kept inside clip.
        private static Rectangle Bounds(RectangleF area, Rectangle clip)
        {
            Rectangle bounds = Rectangle.FromLTRB(
                (int)Math.Floor(area.Left) - 2, (int)Math.Floor(area.Top) - 2,
                (int)Math.Ceiling(area.Right) + 2, (int)Math.Ceiling(area.Bottom) + 2);
            bounds.Intersect(clip);
            return bounds;
        }

        private static RectangleF Around(PointF p, float radius)
        {
            return new RectangleF(p.X - radius, p.Y - radius, radius * 2, radius * 2);
        }

        private static void FillCircle(Graphics g, Brush brush, PointF centre, float radius)
        {
            g.FillEllipse(brush, centre.X - radius, centre.Y - radius, radius * 2, radius * 2);
        }
    }
}
