using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;

namespace ArrowOverlay
{
    // How the game's view has moved: a spot on the base that was at p on screen is now at
    // p * Scale + (X, Y). Clash of Clans' camera only pans and zooms, so this covers every move.
    internal struct ViewMove
    {
        public static readonly ViewMove None = new ViewMove(1, 0, 0);

        public readonly double Scale;
        public readonly double X;
        public readonly double Y;

        public ViewMove(double scale, double x, double y)
        {
            Scale = scale;
            X = x;
            Y = y;
        }

        public PointF Map(PointF p)
        {
            return new PointF((float)(p.X * Scale + X), (float)(p.Y * Scale + Y));
        }

        public PointF Unmap(PointF p)
        {
            return new PointF((float)((p.X - X) / Scale), (float)((p.Y - Y) / Scale));
        }

        // This move followed by next.
        public ViewMove Then(ViewMove next)
        {
            return new ViewMove(Scale * next.Scale, X * next.Scale + next.X, Y * next.Scale + next.Y);
        }
    }

    // Follows the game's pan and zoom by watching the screen; nothing is injected into the game.
    //
    // About 30 times a second it copies the game's part of the screen, shrinks it to a small grey
    // image and lines that up with a reference image (the keyframe). The line-up is a Lucas-Kanade
    // fit: Gauss-Newton steps on the zoom and pan that best map one image onto the other, coarse to
    // fine over an image pyramid, after a brute-force search for the pan at the coarsest level so a
    // fast flick isn't lost. Pixels that disagree with the fit (troops, spell effects) get little or
    // no say (Tukey weights), a change in overall brightness is allowed for, and the screen's edges, where the game's buttons and counters sit and
    // don't move with the base, aren't used at all. Once the view has moved well away from the
    // keyframe, the current image becomes the keyframe, so long pans and big zooms still line up.
    //
    // The screen copy includes the overlay (Windows can't leave out a window painted with
    // UpdateLayeredWindow), so the overlay reports each line it draws (Drawn) and those pixels are
    // left out too. Otherwise the line, which moves with the tracked view, would hold the view back.
    internal sealed class ViewTracker : IDisposable
    {
        public delegate void MovedHandler(ViewTracker sender, ViewMove move);

        private const int ImageWidth = 480; // the shrunk image is about this wide
        private const int LevelCount = 4;
        private const int FrameMs = 33;

        private const double RekeyOverlap = 0.75; // new keyframe once less than this much of it is on screen
        private static readonly double RekeyZoom = Math.Log(1.15); // or the zoom has changed this much
        private const double MaxMedianError = 12; // brightness levels: a worse fit means the base isn't in view
        private const double RedrawPx = 0.3; // report a move once anything on screen has moved this far
        private const int ShownMs = 150; // a replaced drawing can still be on screen this long (display lag)

        private readonly Rectangle area; // the screen pixels watched: whole image pixels at every level
        private readonly int factor; // screen pixels per image pixel, each way

        private Pyramid key;
        private ViewMove startToKey = ViewMove.None;
        private double keyScale = 1, keyX, keyY; // keyframe to now: zoom, and pan in image pixels
        private ViewMove move = ViewMove.None;

        private readonly List<Shape> drawn = new List<Shape>(); // oldest first; locked, as Drawn is called on the UI thread
        private Thread thread;
        private volatile bool stopping;

        // A line through A and B (or a dot at A if they coincide), Reach pixels either side, drawn at Tick.
        private struct Shape
        {
            public int Tick;
            public PointF A;
            public PointF B;
            public float Reach;
        }

        // Watches gameArea (screen pixels) once started.
        public ViewTracker(Rectangle gameArea)
        {
            factor = Math.Max(1, gameArea.Width / ImageWidth);
            int unit = factor << (LevelCount - 1);
            int width = gameArea.Width / unit * unit;
            int height = gameArea.Height / unit * unit;
            area = new Rectangle(gameArea.X + (gameArea.Width - width) / 2, gameArea.Y + (gameArea.Height - height) / 2,
                width, height);
        }

        // Starts watching on a thread of its own, which calls moved whenever the view has moved since
        // the start. Report what the overlay shows (Drawn) first, so the first image leaves it out.
        public void Start(MovedHandler moved)
        {
            thread = new Thread(() => Run(moved));
            thread.IsBackground = true;
            thread.Name = "View tracker";
            thread.Start();
        }

        // The overlay now shows a line through a and b (screen pixels), or a dot at a if they
        // coincide, reaching up to reach pixels from it. It replaces the last one.
        public void Drawn(PointF a, PointF b, float reach)
        {
            lock (drawn)
                drawn.Add(new Shape { Tick = Environment.TickCount, A = a, B = b, Reach = reach });
        }

        internal Rectangle Area
        {
            get { return area; }
        }

        // Since the first image.
        internal ViewMove Move
        {
            get { return move; }
        }

        private void Run(MovedHandler moved)
        {
            try
            {
                using (var capture = new ScreenCapture(area))
                {
                    while (!stopping)
                    {
                        int started = Environment.TickCount;
                        int[] pixels = capture.Grab();
                        if (pixels != null && Add(pixels))
                            moved(this, move);
                        Thread.Sleep(Math.Max(1, FrameMs - unchecked(Environment.TickCount - started)));
                    }
                }
            }
            catch (Exception)
            {
                // Following the view is a bonus: if it fails, the line just stays where it is on screen.
            }
        }

        // Lines up the next image of area (0xAARRGGBB, row by row). Returns true when the move since
        // the start has changed enough to redraw.
        internal bool Add(int[] pixels)
        {
            var frame = new Pyramid(pixels, area.Width, area.Height, factor, LevelCount, OverlayMask());
            if (key == null)
            {
                key = frame;
                return false;
            }

            double s = keyScale, x = keyX, y = keyY, overlap;
            if (!Align(key, frame, ref s, ref x, ref y, out overlap))
                return false; // lost, e.g. behind a menu: keep the last move until the base lines up again
            keyScale = s;
            keyX = x;
            keyY = y;

            ViewMove now = startToKey.Then(ToScreen(s, x, y));
            if (overlap < RekeyOverlap || Math.Abs(Math.Log(s)) > RekeyZoom)
            {
                key = frame;
                startToKey = now;
                keyScale = 1;
                keyX = keyY = 0;
            }
            if (!Differs(now, move))
                return false;
            move = now;
            return true;
        }

        // The image pixels the overlay may be showing on, or null if none: the latest drawing, and
        // any replaced so recently that it may still be on screen.
        private bool[] OverlayMask()
        {
            Shape[] shapes;
            lock (drawn)
            {
                int now = Environment.TickCount;
                for (int i = drawn.Count - 2; i >= 0; i--)
                {
                    if (unchecked(now - drawn[i + 1].Tick) > ShownMs)
                    {
                        drawn.RemoveRange(0, i + 1);
                        break;
                    }
                }
                shapes = drawn.ToArray();
            }
            if (shapes.Length == 0)
                return null;

            int w = area.Width / factor, h = area.Height / factor;
            var mask = new bool[w * h];
            foreach (Shape shape in shapes)
            {
                // Image pixels are blurred and differenced with their neighbours, so a few more are touched.
                double reach = shape.Reach + 3 * factor;
                double dx = shape.B.X - shape.A.X, dy = shape.B.Y - shape.A.Y;
                double length = Math.Sqrt(dx * dx + dy * dy);
                for (int y = 0; y < h; y++)
                {
                    double py = area.Y + factor * y + (factor - 1) / 2.0 - shape.A.Y;
                    for (int x = 0; x < w; x++)
                    {
                        double px = area.X + factor * x + (factor - 1) / 2.0 - shape.A.X;
                        double distance = length >= 1 ? Math.Abs(dx * py - dy * px) / length : Math.Sqrt(px * px + py * py);
                        if (distance <= reach)
                            mask[y * w + x] = true;
                    }
                }
            }
            return mask;
        }

        // An image move (zoom s about the image's centre, then pan (x, y) image pixels) in screen pixels.
        private ViewMove ToScreen(double s, double x, double y)
        {
            // Image pixel i covers screen pixels factor*i to factor*i + factor-1 of area, so the
            // image's centre is the area's centre.
            double centreX = area.X + (area.Width - 1) / 2.0;
            double centreY = area.Y + (area.Height - 1) / 2.0;
            return new ViewMove(s, (1 - s) * centreX + factor * x, (1 - s) * centreY + factor * y);
        }

        // Whether some point of area is placed RedrawPx or more apart by the two moves. The gap
        // changes linearly across the area, so it's largest at a corner.
        private bool Differs(ViewMove a, ViewMove b)
        {
            foreach (PointF corner in new[] { new PointF(area.Left, area.Top), new PointF(area.Right, area.Bottom) })
            {
                PointF pa = a.Map(corner);
                PointF pb = b.Map(corner);
                if (Math.Abs(pa.X - pb.X) >= RedrawPx || Math.Abs(pa.Y - pb.Y) >= RedrawPx)
                    return true;
            }
            return false;
        }

        // Finds the zoom s and pan (x, y) (image pixels, about the centre) that map key onto frame,
        // starting from the values given. overlap is the share of key's pixels that are still on
        // screen. Returns false if the images don't line up.
        private static bool Align(Pyramid key, Pyramid frame, ref double s, ref double x, ref double y, out double overlap)
        {
            // Measured from the image centre, a pan halves with each coarser level and zoom stays the same.
            int top = key.Levels.Length - 1;
            double levelX = x / (1 << top);
            double levelY = y / (1 << top);
            Search(key.Levels[top], frame.Levels[top], s, ref levelX, ref levelY);

            overlap = 0;
            double error = double.MaxValue;
            for (int i = top; i >= 0; i--)
            {
                if (i < top)
                {
                    levelX *= 2;
                    levelY *= 2;
                }
                Fit(key.Levels[i], frame.Levels[i], ref s, ref levelX, ref levelY, out overlap, out error);
            }
            x = levelX;
            y = levelY;
            return error < MaxMedianError && overlap > 0.3 && s > 0.5 && s < 2;
        }

        // Tries every pan within a few pixels of (x, y) at zoom s, and keeps the best.
        private static void Search(Level key, Level frame, double s, ref double x, ref double y)
        {
            const int Reach = 6;
            double bestX = x, bestY = y;
            double best = SearchCost(key, frame, s, x, y);
            for (int dy = -Reach; dy <= Reach; dy++)
            {
                for (int dx = -Reach; dx <= Reach; dx++)
                {
                    double cost = SearchCost(key, frame, s, x + dx, y + dy);
                    if (cost < best)
                    {
                        best = cost;
                        bestX = x + dx;
                        bestY = y + dy;
                    }
                }
            }
            x = bestX;
            y = bestY;
        }

        // Average brightness difference over the pixels still on screen. Each pixel's is capped, so
        // troops and effects can't dominate. Pans that leave too little on screen to judge don't count.
        private static double SearchCost(Level key, Level frame, double s, double x, double y)
        {
            const float Cap = 30f;
            double cost = 0;
            int count = 0;
            foreach (int p in key.Points)
            {
                float value, gx, gy;
                if (frame.Sample(s * key.FromCentreX(p) + x + frame.CentreX, s * key.FromCentreY(p) + y + frame.CentreY,
                    out value, out gx, out gy))
                {
                    cost += Math.Min(Math.Abs(value - key.Image[p]), Cap);
                    count++;
                }
            }
            return count * 5 >= key.Points.Length * 2 ? cost / count : double.MaxValue;
        }

        // Gauss-Newton steps on (s, x, y) at one level: each solves a weighted least-squares fit of
        // the brightness differences, linearised with the frame's gradient. overlap and error (the
        // median brightness difference) describe the last step.
        private static void Fit(Level key, Level frame, ref double s, ref double x, ref double y,
            out double overlap, out double error)
        {
            const int MaxSteps = 10;
            const int MinPoints = 50;
            const double MinSigma = 2.0; // brightness noise floor, so a near-perfect fit doesn't reject everything

            overlap = 0;
            error = double.MaxValue;
            int[] points = key.Points;
            if (points.Length < MinPoints)
                return;
            var residuals = new float[points.Length];
            var gradX = new float[points.Length];
            var gradY = new float[points.Length];
            var histogram = new int[512];

            for (int step = 0; step < MaxSteps; step++)
            {
                Array.Clear(histogram, 0, histogram.Length);
                int count = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    int p = points[i];
                    float value, gx, gy;
                    if (!frame.Sample(s * key.FromCentreX(p) + x + frame.CentreX, s * key.FromCentreY(p) + y + frame.CentreY,
                        out value, out gx, out gy))
                    {
                        residuals[i] = float.NaN;
                        continue;
                    }
                    float r = value - key.Image[p];
                    residuals[i] = r;
                    gradX[i] = gx;
                    gradY[i] = gy;
                    histogram[Math.Max(0, Math.Min(511, (int)Math.Floor(r) + 256))]++;
                    count++;
                }
                overlap = (double)count / points.Length;
                if (count < MinPoints)
                {
                    error = double.MaxValue;
                    return;
                }

                // The typical brightness change (median), taken off every pixel, then the median
                // difference left, which scales Tukey's biweight.
                double shift = Median(histogram, count) - 256;
                Array.Clear(histogram, 0, histogram.Length);
                for (int i = 0; i < points.Length; i++)
                {
                    if (!float.IsNaN(residuals[i]))
                        histogram[Math.Min(511, (int)Math.Abs(residuals[i] - shift))]++;
                }
                error = Median(histogram, count);
                double cut = 4.685 * Math.Max(MinSigma, 1.4826 * error);
                double h00 = 0, h01 = 0, h02 = 0, h11 = 0, h12 = 0, h22 = 0, b0 = 0, b1 = 0, b2 = 0;
                for (int i = 0; i < points.Length; i++)
                {
                    double r = residuals[i] - shift;
                    if (!(Math.Abs(r) < cut))
                        continue; // off screen (NaN) or an outlier
                    double t = r / cut;
                    double w = (1 - t * t) * (1 - t * t);

                    // Derivatives of the sampled brightness by s, x and y.
                    double gx = gradX[i], gy = gradY[i];
                    double js = gx * key.FromCentreX(points[i]) + gy * key.FromCentreY(points[i]);
                    h00 += w * js * js;
                    h01 += w * js * gx;
                    h02 += w * js * gy;
                    h11 += w * gx * gx;
                    h12 += w * gx * gy;
                    h22 += w * gy * gy;
                    b0 += w * js * r;
                    b1 += w * gx * r;
                    b2 += w * gy * r;
                }

                double ds, dx, dy;
                if (!Solve(h00, h01, h02, h11, h12, h22, b0, b1, b2, out ds, out dx, out dy))
                {
                    error = double.MaxValue; // nothing to line up against, e.g. a plain screen
                    return;
                }
                s -= ds;
                x -= dx;
                y -= dy;
                if (Math.Abs(ds) * key.Width < 0.02 && Math.Abs(dx) < 0.01 && Math.Abs(dy) < 0.01)
                    break;
            }
        }

        // The median of count values binned by whole brightness levels (bin i holds i to i+1),
        // assuming each bin's values are spread evenly across it.
        private static double Median(int[] histogram, int count)
        {
            double half = count / 2.0;
            int seen = 0;
            for (int i = 0; i < histogram.Length; i++)
            {
                if (seen + histogram[i] >= half)
                    return i + (half - seen) / histogram[i];
                seen += histogram[i];
            }
            return histogram.Length;
        }

        // Solves the symmetric 3x3 system A d = b by Cramer's rule. False if A is (nearly) singular.
        private static bool Solve(double a00, double a01, double a02, double a11, double a12, double a22,
            double b0, double b1, double b2, out double d0, out double d1, out double d2)
        {
            double c00 = a11 * a22 - a12 * a12;
            double c01 = a02 * a12 - a01 * a22;
            double c02 = a01 * a12 - a02 * a11;
            double det = a00 * c00 + a01 * c01 + a02 * c02;
            d0 = d1 = d2 = 0;
            if (!(det > 1e-6 * a00 * a11 * a22))
                return false;
            double c11 = a00 * a22 - a02 * a02;
            double c12 = a01 * a02 - a00 * a12;
            double c22 = a00 * a11 - a01 * a01;
            d0 = (c00 * b0 + c01 * b1 + c02 * b2) / det;
            d1 = (c01 * b0 + c11 * b1 + c12 * b2) / det;
            d2 = (c02 * b0 + c12 * b1 + c22 * b2) / det;
            return true;
        }

        public void Dispose()
        {
            stopping = true;
            if (thread != null)
                thread.Join(1000);
        }

        // A screen image shrunk to grey, then halved for each coarser level. masked (or null) marks
        // the shrunk image's pixels that aren't to be used.
        private sealed class Pyramid
        {
            public readonly Level[] Levels;

            public Pyramid(int[] pixels, int width, int height, int factor, int levelCount, bool[] masked)
            {
                // Average each factor x factor block of screen pixels, as R + 2G + B.
                int w = width / factor, h = height / factor;
                var image = new float[w * h];
                for (int row = 0; row < h * factor; row++)
                {
                    int p = row * width;
                    int o = row / factor * w;
                    for (int x = 0; x < w; x++, o++)
                    {
                        int sum = 0;
                        for (int end = p + factor; p < end; p++)
                        {
                            int c = pixels[p];
                            sum += (c >> 16 & 0xFF) + (c >> 7 & 0x1FE) + (c & 0xFF);
                        }
                        image[o] += sum;
                    }
                }
                float norm = 1f / (4 * factor * factor); // to 0-255
                for (int i = 0; i < image.Length; i++)
                    image[i] *= norm;
                image = Blur(image, w, h);

                Levels = new Level[levelCount];
                Levels[0] = new Level(image, w, h, masked);
                for (int i = 1; i < levelCount; i++)
                {
                    image = Halve(image, w, h);
                    masked = HalveMask(masked, w, h);
                    w /= 2;
                    h /= 2;
                    Levels[i] = new Level(image, w, h, masked);
                }
            }

            // A pixel is masked if any of the four it's made from is.
            private static bool[] HalveMask(bool[] masked, int w, int h)
            {
                if (masked == null)
                    return null;
                int hw = w / 2, hh = h / 2;
                var half = new bool[hw * hh];
                for (int y = 0; y < hh; y++)
                {
                    for (int x = 0; x < hw; x++)
                    {
                        int p = 2 * y * w + 2 * x;
                        half[y * hw + x] = masked[p] || masked[p + 1] || masked[p + w] || masked[p + w + 1];
                    }
                }
                return half;
            }

            // A [1 2 1] blur each way, so sharp detail doesn't pull the fit to whole pixels (aliasing).
            private static float[] Blur(float[] image, int w, int h)
            {
                var across = (float[])image.Clone();
                for (int y = 0; y < h; y++)
                    for (int x = 1, p = y * w + 1; x < w - 1; x++, p++)
                        across[p] = (image[p - 1] + 2 * image[p] + image[p + 1]) * 0.25f;
                var both = (float[])across.Clone();
                for (int p = w; p < w * (h - 1); p++)
                    both[p] = (across[p - w] + 2 * across[p] + across[p + w]) * 0.25f;
                return both;
            }

            private static float[] Halve(float[] image, int w, int h)
            {
                int hw = w / 2, hh = h / 2;
                var half = new float[hw * hh];
                for (int y = 0; y < hh; y++)
                {
                    for (int x = 0; x < hw; x++)
                    {
                        int p = 2 * y * w + 2 * x;
                        half[y * hw + x] = (image[p] + image[p + 1] + image[p + w] + image[p + w + 1]) * 0.25f;
                    }
                }
                return half;
            }
        }

        // One level of a pyramid: the grey image (0-255), its gradient, and the pixels lined up.
        private sealed class Level
        {
            // The part of the image that's used, as fractions of its size. The game's buttons and
            // counters sit outside it, along the edges.
            private const double MaskLeft = 0.05, MaskRight = 0.95, MaskTop = 0.12, MaskBottom = 0.82;
            private const float MinGradient = 2f; // flat pixels say nothing about the move, so skip them

            public readonly int Width;
            public readonly int Height;
            public readonly double CentreX;
            public readonly double CentreY;
            public readonly float[] Image;
            public readonly int[] Points; // inside the mask, not masked and not flat: the pixels lined up

            private readonly float[] gradX;
            private readonly float[] gradY;
            private readonly bool[] masked; // or null
            private readonly double left, right, top, bottom; // the mask, where samples may land

            public Level(float[] image, int width, int height, bool[] masked)
            {
                Width = width;
                Height = height;
                CentreX = (width - 1) / 2.0;
                CentreY = (height - 1) / 2.0;
                Image = image;
                this.masked = masked;
                left = width * MaskLeft;
                right = width * MaskRight - 1;
                top = height * MaskTop;
                bottom = height * MaskBottom - 1;

                gradX = new float[image.Length];
                gradY = new float[image.Length];
                var points = new List<int>();
                for (int y = 1; y < height - 1; y++)
                {
                    for (int x = 1; x < width - 1; x++)
                    {
                        int p = y * width + x;
                        float gx = (image[p + 1] - image[p - 1]) * 0.5f;
                        float gy = (image[p + width] - image[p - width]) * 0.5f;
                        gradX[p] = gx;
                        gradY[p] = gy;
                        if (x >= left && x <= right && y >= top && y <= bottom && gx * gx + gy * gy >= MinGradient * MinGradient
                            && (masked == null || !masked[p]))
                            points.Add(p);
                    }
                }
                Points = points.ToArray();
            }

            public double FromCentreX(int p)
            {
                return p % Width - CentreX;
            }

            public double FromCentreY(int p)
            {
                return p / Width - CentreY;
            }

            // The brightness and gradient at (x, y) in pixels, between pixels by bilinear
            // interpolation. False if (x, y) is outside the mask or next to a masked pixel.
            public bool Sample(double x, double y, out float value, out float gx, out float gy)
            {
                value = gx = gy = 0;
                if (!(x >= left && x <= right && y >= top && y <= bottom))
                    return false;
                int x0 = (int)x, y0 = (int)y;
                int p = y0 * Width + x0;
                if (masked != null && (masked[p] || masked[p + 1] || masked[p + Width] || masked[p + Width + 1]))
                    return false;
                float fx = (float)(x - x0), fy = (float)(y - y0);
                value = Lerp(Image, p, fx, fy);
                gx = Lerp(gradX, p, fx, fy);
                gy = Lerp(gradY, p, fx, fy);
                return true;
            }

            private float Lerp(float[] a, int p, float fx, float fy)
            {
                float upper = a[p] + (a[p + 1] - a[p]) * fx;
                float lower = a[p + Width] + (a[p + Width + 1] - a[p + Width]) * fx;
                return upper + (lower - upper) * fy;
            }
        }

        // Copies area of the screen into memory.
        private sealed class ScreenCapture : IDisposable
        {
            private readonly Rectangle area;
            private readonly IntPtr screenDC;
            private readonly IntPtr memDC;
            private readonly IntPtr dib;
            private readonly IntPtr oldBitmap;
            private readonly IntPtr bits;
            private readonly int[] pixels;

            public ScreenCapture(Rectangle area)
            {
                this.area = area;
                var header = new NativeMethods.BITMAPINFOHEADER();
                header.biSize = Marshal.SizeOf(typeof(NativeMethods.BITMAPINFOHEADER));
                header.biWidth = area.Width;
                header.biHeight = -area.Height; // top-down
                header.biPlanes = 1;
                header.biBitCount = 32;
                dib = NativeMethods.CreateDIBSection(IntPtr.Zero, ref header, 0, out bits, IntPtr.Zero, 0);
                if (dib == IntPtr.Zero)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                screenDC = NativeMethods.GetDC(IntPtr.Zero);
                memDC = NativeMethods.CreateCompatibleDC(screenDC);
                oldBitmap = NativeMethods.SelectObject(memDC, dib);
                pixels = new int[area.Width * area.Height];
            }

            // The area's pixels now, or null if the screen can't be copied (e.g. it's locked).
            public int[] Grab()
            {
                if (!NativeMethods.BitBlt(memDC, 0, 0, area.Width, area.Height, screenDC, area.X, area.Y, NativeMethods.SRCCOPY))
                    return null;
                NativeMethods.GdiFlush();
                Marshal.Copy(bits, pixels, 0, pixels.Length);
                return pixels;
            }

            public void Dispose()
            {
                NativeMethods.SelectObject(memDC, oldBitmap);
                NativeMethods.DeleteDC(memDC);
                NativeMethods.ReleaseDC(IntPtr.Zero, screenDC);
                NativeMethods.DeleteObject(dib);
            }
        }
    }
}
