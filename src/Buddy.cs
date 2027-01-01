using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace StayDown
{
    // The character: a little app window. Asleep when nothing is running, awake while it keeps watch.
    public class Buddy : Viewbox
    {
        static readonly Brush Ink = B("#22304D"), Butter = B("#FFCF5C"), Blush = B("#F58A72");

        readonly bool moves = SystemParameters.ClientAreaAnimation;     // the Windows "Animation effects" setting
        readonly List<Action> starts = new List<Action>();
        readonly List<Clock> running = new List<Clock>();
        readonly TranslateTransform jump = new TranslateTransform();
        readonly ScaleTransform squash = new ScaleTransform();
        UIElement peekEye, peekLid;
        int pokes; DateTime lastPoke, sulkUntil;

        public event Action FedUp;      // poked too many times in a row

        public Buddy(bool awake, double size)
        {
            Width = size; Height = size * 104 / 120; SnapsToDevicePixels = false;
            AutomationProperties.SetName(this, awake ? "Awake: a block is running" : "Asleep: nothing is running");

            TransformGroup whole = new TransformGroup(); whole.Children.Add(squash); whole.Children.Add(jump);
            Canvas c = new Canvas { Width = 120, Height = 104, RenderTransformOrigin = new Point(0.5, 1), RenderTransform = whole };
            Child = c;
            Put(c, new Rectangle { Width = 18, Height = 16, RadiusX = 7, RadiusY = 7, Fill = Blush }, 32, 88);
            Put(c, new Rectangle { Width = 18, Height = 16, RadiusX = 7, RadiusY = 7, Fill = Blush }, 70, 88);

            // Everything above the feet breathes together
            ScaleTransform breath = new ScaleTransform();
            Canvas body = new Canvas { Width = 120, Height = 104, RenderTransformOrigin = new Point(0.5, 0.9), RenderTransform = breath };
            c.Children.Add(body);
            double pace = awake ? 1.6 : 2.4;
            Loop(breath, ScaleTransform.ScaleYProperty, pace * 2, 0, 1, pace, awake ? 0.98 : 0.955, pace * 2, 1);
            Loop(breath, ScaleTransform.ScaleXProperty, pace * 2, 0, 1, pace, awake ? 1.008 : 1.02, pace * 2, 1);

            Put(body, new Rectangle { Width = 104, Height = 80, RadiusX = 22, RadiusY = 22, Fill = Butter, Stroke = Ink, StrokeThickness = 4 }, 8, 14);
            for (int i = 0; i < 3; i++) Put(body, new Ellipse { Width = 7, Height = 7, Fill = i == 0 ? Blush : Ink }, 24 + i * 11, 26);
            Put(body, new Ellipse { Width = 14, Height = 9, Fill = Blush }, 22, 65);
            Put(body, new Ellipse { Width = 14, Height = 9, Fill = Blush }, 84, 65);

            if (awake)
            {
                // Glances left, then right, while keeping watch
                TranslateTransform glance = new TranslateTransform();
                Canvas eyes = new Canvas { RenderTransform = glance };
                eyes.Children.Add(Eye(37)); eyes.Children.Add(Eye(72));
                body.Children.Add(eyes);
                Loop(glance, TranslateTransform.XProperty, 11, 0, 0, 3, 0, 3.25, -5, 4.6, -5, 4.85, 0, 7.5, 0, 7.75, 5, 9, 5, 9.25, 0, 11, 0);
                Line(body, "M 53,68 Q 60,75 67,68", 4);
            }
            else
            {
                peekLid = Line(body, "M 35,54 Q 43,62 51,54", 4);
                peekEye = Eye(37); peekEye.Opacity = 0; body.Children.Add(peekEye);
                Line(body, "M 69,54 Q 77,62 85,54", 4);
                Line(body, "M 56,69 Q 60,72 64,69", 4);
                Snore(c, "M 96,8 L 105,8 L 96,18 L 105,18", 3.5, 0);
                Snore(c, "M 111,-3 L 117,-3 L 111,4 L 117,4", 3, 0.6);
            }

            MouseLeftButtonDown += delegate { Poke(); };
            Loaded += delegate { foreach (Action a in starts) a(); };
        }

        // Call this when taking the buddy off screen, or its animations keep using the processor.
        // Just clearing the animations isn't enough: their clocks tick on until the next garbage collection.
        public void Stop() { foreach (Clock c in running) c.Controller.Remove(); running.Clear(); }

        // Lands with a stomp, for when an app has just been put back down
        public void Stomp() { Hop(20, 0.86); }

        void Poke()
        {
            DateTime now = DateTime.UtcNow;
            if (now < sulkUntil) return;
            pokes = now - lastPoke < TimeSpan.FromSeconds(1.5) ? pokes + 1 : 1;
            lastPoke = now;
            if (pokes == 8) { Sulk(now); return; }
            Hop(9, 0.94);
            if (peekEye == null) return;
            // One eye opens to see who that was
            Once(peekEye, OpacityProperty, 0, 0, 0.1, 1, 1.5, 1, 1.6, 0);
            Once(peekLid, OpacityProperty, 0, 1, 0.1, 0, 1.5, 0, 1.6, 1);
        }

        // Goes down behind the taskbar for a few seconds
        void Sulk(DateTime now)
        {
            pokes = 0; sulkUntil = now.AddSeconds(4);
            Once(jump, TranslateTransform.YProperty, 0, 0, 0.15, -8, 0.5, 120, 3.4, 120, 3.8, -6, 4, 0);
            if (FedUp != null) FedUp();
        }

        void Hop(double height, double flat)
        {
            Once(jump, TranslateTransform.YProperty, 0, 0, 0.16, -height, 0.32, 0);
            Once(squash, ScaleTransform.ScaleYProperty, 0, 1, 0.3, 1, 0.39, flat, 0.6, 1);
            Once(squash, ScaleTransform.ScaleXProperty, 0, 1, 0.3, 1, 0.39, 2 - flat, 0.6, 1);
        }

        void Snore(Canvas c, string d, double w, double delay)
        {
            TranslateTransform rise = new TranslateTransform();
            UIElement z = Line(c, d, w); z.RenderTransform = rise;
            Loop(rise, TranslateTransform.YProperty, 4.8, 0, 5, delay, 5, 3.6 + delay, -5, 4.8, -5);
            Loop(z, OpacityProperty, 4.8, 0, 0, delay, 0, 0.8 + delay, 1, 2.6 + delay, 1, 3.6 + delay, 0, 4.8, 0);
        }

        Canvas Eye(double x)
        {
            ScaleTransform lid = new ScaleTransform();
            Canvas eye = new Canvas { Width = 12, Height = 16, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = lid };
            Put(eye, new Ellipse { Width = 12, Height = 16, Fill = Ink }, 0, 0);
            Put(eye, new Ellipse { Width = 4, Height = 5, Fill = Brushes.White }, 6, 3);
            Canvas.SetLeft(eye, x); Canvas.SetTop(eye, 46);
            Loop(lid, ScaleTransform.ScaleYProperty, 5, 0, 1, 4.7, 1, 4.8, 0.1, 4.9, 1, 5, 1);
            return eye;
        }

        // ---- animation helpers; frames are time, value pairs in seconds

        static DoubleAnimationUsingKeyFrames Frames(double[] f)
        {
            DoubleAnimationUsingKeyFrames a = new DoubleAnimationUsingKeyFrames();
            for (int i = 0; i < f.Length; i += 2)
                a.KeyFrames.Add(new EasingDoubleKeyFrame(f[i + 1], KeyTime.FromTimeSpan(TimeSpan.FromSeconds(f[i])), new SineEase { EasingMode = EasingMode.EaseInOut }));
            return a;
        }

        void Loop(IAnimatable on, DependencyProperty p, double seconds, params double[] frames)
        {
            if (!moves) return;
            starts.Add(delegate
            {
                DoubleAnimationUsingKeyFrames a = Frames(frames);
                a.Duration = TimeSpan.FromSeconds(seconds); a.RepeatBehavior = RepeatBehavior.Forever;
                Timeline.SetDesiredFrameRate(a, 20);      // these never stop, so keep them cheap. One-off moves run at the full rate.
                // Join the loop where the clock says it is, so redrawing the page doesn't restart it
                a.BeginTime = TimeSpan.FromSeconds(-(DateTime.UtcNow.TimeOfDay.TotalSeconds % seconds));
                AnimationClock clock = a.CreateClock();
                running.Add(clock);
                on.ApplyAnimationClock(p, clock);
            });
        }

        void Once(IAnimatable on, DependencyProperty p, params double[] frames)
        {
            if (!moves) return;
            DoubleAnimationUsingKeyFrames a = Frames(frames);
            a.FillBehavior = FillBehavior.Stop;
            on.BeginAnimation(p, a);
        }

        // ---- drawing helpers

        static Brush B(string hex) { SolidColorBrush b = new SolidColorBrush(Look.C(hex)); b.Freeze(); return b; }

        static void Put(Canvas c, UIElement e, double x, double y) { Canvas.SetLeft(e, x); Canvas.SetTop(e, y); c.Children.Add(e); }

        static UIElement Line(Canvas c, string d, double w)
        {
            Path p = new Path { Data = Geometry.Parse(d), Stroke = Ink, StrokeThickness = w, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round, StrokeLineJoin = PenLineJoin.Round };
            c.Children.Add(p);
            return p;
        }
    }
}
