using System;
using System.Diagnostics;
using System.Drawing;

namespace ArrowOverlay
{
    // Self-check for ViewTracker: a made-up base is panned, zoomed and flicked under a HUD that
    // doesn't move, with "troops" running about and the overlay's line drawn where the tracker
    // last put it, and the tracked move must keep spots on the base within MaxErrorPx of where
    // they really are. Partway, the screen cuts to somewhere else for a
    // few frames (like a menu): the move must hold still and pick up again after. Run test.bat.
    internal static class TrackerTest
    {
        private const double MaxErrorPx = 2.0;
        private const int WorldWidth = 2600, WorldHeight = 2000;

        private static int Main()
        {
            var rng = new Random(1);
            float[] world = MakeWorld(rng);
            var tracker = new ViewTracker(new Rectangle(0, 0, 1920, 1080));
            Rectangle area = tracker.Area;
            var pixels = new int[area.Width * area.Height];

            // The camera: screen = zoom * world + offset. Each step is (frames, pan x, pan y, zoom per
            // frame, zoom centre x, y, cut away): a pan, a zoom about the cursor, a fast flick, a cut
            // away, and back.
            double zoom = 1, offsetX = 960 - WorldWidth / 2, offsetY = 540 - WorldHeight / 2;
            double[][] path =
            {
                new double[] { 3, 0, 0, 1, 0, 0, 0 },
                new double[] { 15, 25, 10, 1, 0, 0, 0 },
                new double[] { 12, 0, 0, 1.03, 1200, 500, 0 },
                new double[] { 4, -120, 60, 1, 0, 0, 0 },
                new double[] { 3, 0, 0, 1, 0, 0, 1 },
                new double[] { 15, 0, 0, 1 / 1.03, 700, 600, 0 },
                new double[] { 10, 40, -30, 1, 0, 0, 0 },
                new double[] { 5, 0, 0, 1, 0, 0, 0 },
            };
            double startZoom = zoom, startX = offsetX, startY = offsetY;
            var troops = new PointF[40];
            for (int i = 0; i < troops.Length; i++)
                troops[i] = new PointF(rng.Next(area.Width), rng.Next(area.Height));

            // The overlay's line, by where it was on screen at the start.
            var lineA = new PointF(area.X + area.Width * 0.3f, area.Y + area.Height * 0.4f);
            var lineB = new PointF(area.X + area.Width * 0.7f, area.Y + area.Height * 0.6f);

            // Spots on the base, by where they were on screen at the start.
            var spots = new PointF[9];
            for (int i = 0; i < spots.Length; i++)
                spots[i] = new PointF(area.Width * (0.2f + 0.3f * (i % 3)), area.Height * (0.25f + 0.25f * (i / 3)));

            double worst = 0;
            int frames = 0;
            var timer = new Stopwatch();
            foreach (double[] step in path)
            {
                for (int f = 0; f < step[0]; f++)
                {
                    offsetX = step[4] + (offsetX - step[4]) * step[3] + step[1];
                    offsetY = step[5] + (offsetY - step[5]) * step[3] + step[2];
                    zoom *= step[3];
                    for (int i = 0; i < troops.Length; i++)
                        troops[i] = new PointF(troops[i].X + rng.Next(-15, 16), troops[i].Y + rng.Next(-15, 16));
                    bool cut = step[6] != 0;
                    Render(world, zoom, offsetX + (cut ? 900 : 0), offsetY - (cut ? 600 : 0), troops, rng, area, pixels);
                    PointF a = tracker.Move.Map(lineA), b = tracker.Move.Map(lineB);
                    DrawLine(pixels, area, a, b, 4f);
                    tracker.Drawn(a, b, 12f);

                    ViewMove before = tracker.Move;
                    timer.Start();
                    tracker.Add(pixels);
                    timer.Stop();
                    frames++;
                    if (cut)
                    {
                        bool held = tracker.Move.Scale == before.Scale && tracker.Move.X == before.X && tracker.Move.Y == before.Y;
                        Console.WriteLine("frame {0,2}  cut away, move {1}", frames, held ? "held" : "CHANGED");
                        if (!held)
                            worst = double.PositiveInfinity;
                        continue;
                    }

                    double scale = zoom / startZoom;
                    var truth = new ViewMove(scale, offsetX - scale * startX, offsetY - scale * startY);
                    double error = 0;
                    foreach (PointF spot in spots)
                    {
                        PointF want = truth.Map(spot), got = tracker.Move.Map(spot);
                        error = Math.Max(error, Math.Sqrt((want.X - got.X) * (want.X - got.X) + (want.Y - got.Y) * (want.Y - got.Y)));
                    }
                    worst = Math.Max(worst, error);
                    Console.WriteLine("frame {0,2}  zoom {1:0.000}  error {2:0.00} px", frames, zoom, error);
                }
            }

            Console.WriteLine("worst error {0:0.00} px, {1:0.0} ms a frame", worst, timer.Elapsed.TotalMilliseconds / frames);
            bool ok = worst <= MaxErrorPx;
            Console.WriteLine(ok ? "PASS" : "FAIL");
            return ok ? 0 : 1;
        }

        // Grass-like noise at a few sizes, with buildings: flat blocks with dark outlines.
        private static float[] MakeWorld(Random rng)
        {
            var world = new float[WorldWidth * WorldHeight];
            foreach (int cell in new[] { 64, 16, 4 })
            {
                int gw = WorldWidth / cell + 2, gh = WorldHeight / cell + 2;
                var grid = new float[gw * gh];
                for (int i = 0; i < grid.Length; i++)
                    grid[i] = (float)rng.NextDouble() * cell * 0.6f;
                for (int y = 0; y < WorldHeight; y++)
                {
                    for (int x = 0; x < WorldWidth; x++)
                    {
                        float fx = (float)x / cell, fy = (float)y / cell;
                        int gx = (int)fx, gy = (int)fy;
                        fx -= gx;
                        fy -= gy;
                        int g = gy * gw + gx;
                        float upper = grid[g] + (grid[g + 1] - grid[g]) * fx;
                        float lower = grid[g + gw] + (grid[g + gw + 1] - grid[g + gw]) * fx;
                        world[y * WorldWidth + x] += 60 + upper + (lower - upper) * fy;
                    }
                }
            }
            for (int b = 0; b < 600; b++)
            {
                int w = rng.Next(20, 120), h = rng.Next(20, 120);
                int left = rng.Next(WorldWidth - w), top = rng.Next(WorldHeight - h);
                float shade = rng.Next(40, 220);
                for (int y = top; y < top + h; y++)
                {
                    for (int x = left; x < left + w; x++)
                    {
                        bool edge = x - left < 3 || left + w - x <= 3 || y - top < 3 || top + h - y <= 3;
                        world[y * WorldWidth + x] = edge ? 20 : shade;
                    }
                }
            }
            return world;
        }

        private static void Render(float[] world, double zoom, double offsetX, double offsetY, PointF[] troops,
            Random rng, Rectangle area, int[] pixels)
        {
            Rectangle[] hud =
            {
                new Rectangle(0, 0, 350, 220), new Rectangle(1640, 0, 280, 360), new Rectangle(0, 860, 1920, 220),
                new Rectangle(860, 20, 200, 80), new Rectangle(1450, 260, 200, 70),
            };
            float flicker = rng.Next(-3, 4); // e.g. video compression noise
            for (int y = 0; y < area.Height; y++)
            {
                double wy = (area.Y + y - offsetY) / zoom;
                for (int x = 0; x < area.Width; x++)
                {
                    double wx = (area.X + x - offsetX) / zoom;
                    float v = 0;
                    if (wx >= 0 && wy >= 0 && wx < WorldWidth - 1 && wy < WorldHeight - 1)
                    {
                        int x0 = (int)wx, y0 = (int)wy;
                        float fx = (float)(wx - x0), fy = (float)(wy - y0);
                        int p = y0 * WorldWidth + x0;
                        float upper = world[p] + (world[p + 1] - world[p]) * fx;
                        float lower = world[p + WorldWidth] + (world[p + WorldWidth + 1] - world[p + WorldWidth]) * fx;
                        v = upper + (lower - upper) * fy + flicker;
                    }
                    pixels[y * area.Width + x] = Grey(v);
                }
            }
            foreach (PointF t in troops)
                Fill(pixels, area, new Rectangle((int)t.X, (int)t.Y, 18, 18), 250);
            foreach (Rectangle r in hud)
            {
                Fill(pixels, area, r, 30);
                Fill(pixels, area, new Rectangle(r.X + 20, r.Y + 20, r.Width / 2, r.Height / 3), 230); // its text
            }
        }

        // A bright line through a and b, right across the area, as the overlay draws it.
        private static void DrawLine(int[] pixels, Rectangle area, PointF a, PointF b, float width)
        {
            double dx = b.X - a.X, dy = b.Y - a.Y, length = Math.Sqrt(dx * dx + dy * dy);
            for (int y = 0; y < area.Height; y++)
            {
                for (int x = 0; x < area.Width; x++)
                {
                    if (Math.Abs(dx * (area.Y + y - a.Y) - dy * (area.X + x - a.X)) / length <= width / 2)
                        pixels[y * area.Width + x] = Grey(250);
                }
            }
        }

        private static void Fill(int[] pixels, Rectangle area, Rectangle r, float v)
        {
            r.Offset(-area.X, -area.Y);
            r.Intersect(new Rectangle(0, 0, area.Width, area.Height));
            for (int y = r.Top; y < r.Bottom; y++)
                for (int x = r.Left; x < r.Right; x++)
                    pixels[y * area.Width + x] = Grey(v);
        }

        private static int Grey(float v)
        {
            int g = Math.Max(0, Math.Min(255, (int)v));
            return unchecked((int)0xFF000000) | g << 16 | g << 8 | g;
        }
    }
}
