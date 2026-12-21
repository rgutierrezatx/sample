using System;
using System.Windows;
using System.Windows.Media;

namespace YourApp.Controls
{
    /// <summary>
    /// Draws the moving parts of the counting wheel: the slot ring, the spokes, four suction arms and the
    /// cards they carry. Place it over the machine drawing at the drawing's full size (560 x 330), between
    /// the wheel disc and the hub cap. All coordinates below are drawing coordinates.
    ///
    /// Each arm is fixed to the wheel and turns with it, anticlockwise. Its forearm bends at the elbow:
    /// as the arm comes round to the hopper the forearm swings straight out so the suction cup touches
    /// the front card, then folds back to pull the card off. The arm carries it over the RFID and barcode
    /// readers and lets go at the diverter, where the card slides down the chute to the output tray.
    ///
    /// Everything is worked out from one number, the wheel's phase, so the arms, cards and wheel can never
    /// drift out of step. When stopped, the wheel holds its position and carries on from there.
    /// </summary>
    public class CountingWheel : FrameworkElement
    {
        public static readonly DependencyProperty IsRunningProperty = DependencyProperty.Register(
            nameof(IsRunning), typeof(bool), typeof(CountingWheel), new PropertyMetadata(false, onIsRunningChanged));

        public static readonly DependencyProperty SecondsPerTurnProperty = DependencyProperty.Register(
            nameof(SecondsPerTurn), typeof(double), typeof(CountingWheel), new PropertyMetadata(2.4));

        public bool IsRunning
        {
            get => (bool)GetValue(IsRunningProperty);
            set => SetValue(IsRunningProperty, value);
        }

        /// <summary>Time for one full turn. With four arms, a card is picked every quarter of this.</summary>
        public double SecondsPerTurn
        {
            get => (double)GetValue(SecondsPerTurnProperty);
            set => SetValue(SecondsPerTurnProperty, value);
        }

        // Wheel geometry
        private static readonly Point centre = new Point(282, 150);
        private const double shoulderRadius = 34;
        private const double upperArmLength = 38;    // shoulder to elbow (elbow at radius 72)
        private const double forearmLength = 40;     // elbow to suction cup

        // Where the arms pick and release, as angles in degrees (0 = right, 90 = down).
        // At the pick angle a straight arm's cup is at (392, 173), on the hopper's front card.
        private const double pickAngle = 12;
        // Fraction of a turn from pick to release: 232 degrees anticlockwise, at the diverter (187, 189).
        private const double releaseAt = 232.0 / 360.0;
        // Released cards slide from the cup to here, the far end of the output chute.
        private static readonly Point outputTrayEnd = new Point(116, 216);
        private const double slideLength = 0.155;    // fraction of a turn the slide takes

        private static readonly Pen slotPen = frozen(new Pen(brush("#5C5C5C"), 16) { DashStyle = new DashStyle(new[] { 0.31, 0.84 }, 0), DashCap = PenLineCap.Flat });
        private static readonly Pen ringPen = frozen(new Pen(brush("#A6A6A6"), 1.5));
        private static readonly Pen spokePen = frozen(new Pen(brush("#B9B9B9"), 5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Pen upperArmPen = frozen(new Pen(brush("#6E6E6E"), 6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Pen forearmPen = frozen(new Pen(brush("#8C8C8C"), 4) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Pen cupPen = frozen(new Pen(brush("#2B2B2B"), 3) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
        private static readonly Pen cardPen = frozen(new Pen(brush("#8C8C8C"), 0.8));
        private static readonly Brush jointBrush = brush("#4A4A4A");
        private static readonly Brush cardBrush = Brushes.White;

        private double phase;            // 0 to 1, how far through the current turn the wheel is
        private TimeSpan lastFrame;
        private bool hooked;

        public CountingWheel()
        {
            IsHitTestVisible = false;
            Loaded += (s, e) => updateHook();
            Unloaded += (s, e) => unhook();
        }

        private static void onIsRunningChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((CountingWheel)d).updateHook();
        }

        // Only run the frame loop while running, loaded and animations are allowed (reduced motion is respected).
        private void updateHook()
        {
            if (IsRunning && IsLoaded && SystemParameters.ClientAreaAnimation)
            {
                if (hooked) return;
                lastFrame = TimeSpan.Zero;
                CompositionTarget.Rendering += onRendering;
                hooked = true;
            }
            else
            {
                unhook();
            }
        }

        private void unhook()
        {
            if (!hooked) return;
            CompositionTarget.Rendering -= onRendering;
            hooked = false;
        }

        private void onRendering(object sender, EventArgs e)
        {
            var now = ((RenderingEventArgs)e).RenderingTime;
            if (lastFrame != TimeSpan.Zero && now > lastFrame && SecondsPerTurn > 0)
            {
                phase = (phase + (now - lastFrame).TotalSeconds / SecondsPerTurn) % 1.0;
                InvalidateVisual();
            }
            lastFrame = now;
        }

        protected override void OnRender(DrawingContext dc)
        {
            var wheelAngle = -360 * phase;

            // Slot ring and spokes
            dc.PushTransform(new RotateTransform(wheelAngle, centre.X, centre.Y));
            dc.DrawEllipse(null, slotPen, centre, 88, 88);
            dc.DrawEllipse(null, ringPen, centre, 70, 70);
            for (var i = 0; i < 4; i++)
            {
                var a = i * 45;
                dc.DrawLine(spokePen, along(centre, a, 58), along(centre, a + 180, 58));
            }
            dc.Pop();

            // Arms, a quarter turn apart. q is how far each arm is past its last pick.
            for (var k = 0; k < 4; k++)
            {
                var q = (phase + k / 4.0) % 1.0;
                drawArm(dc, q);
            }
        }

        private void drawArm(DrawingContext dc, double q)
        {
            var armAngle = pickAngle - 360 * q;
            var bend = bendAt(q);
            var shoulder = along(centre, armAngle, shoulderRadius);
            var elbow = along(centre, armAngle, shoulderRadius + upperArmLength);
            var forearmAngle = armAngle + bend;
            var cup = along(elbow, forearmAngle, forearmLength);

            // A card that has just been let go slides down the chute (drawn under the arm)
            if (q >= releaseAt && q < releaseAt + slideLength)
            {
                var s = (q - releaseAt) / slideLength;
                var from = cupAt(releaseAt);
                var at = new Point(from.X + (outputTrayEnd.X - from.X) * s, from.Y + (outputTrayEnd.Y - from.Y) * s);
                var tilt = lerp(pickAngle - 360 * releaseAt + bendAt(releaseAt) + 90, -15, Math.Min(1, s * 3));
                var opacity = s < 0.75 ? 1 : 1 - (s - 0.75) / 0.25;
                drawCard(dc, at, tilt, opacity);
            }

            dc.DrawLine(upperArmPen, shoulder, elbow);
            dc.DrawLine(forearmPen, elbow, cup);
            dc.DrawEllipse(jointBrush, null, elbow, 3.5, 3.5);

            // Suction cup: a short bar across the end of the forearm
            dc.DrawLine(cupPen, along(cup, forearmAngle + 90, 5), along(cup, forearmAngle - 90, 5));

            // The card held against the cup, from the pick until the release
            if (q < releaseAt)
            {
                drawCard(dc, along(cup, forearmAngle, 3.5), forearmAngle + 90, 1);
            }
        }

        private static void drawCard(DrawingContext dc, Point middle, double angle, double opacity)
        {
            dc.PushOpacity(opacity);
            dc.PushTransform(new RotateTransform(angle, middle.X, middle.Y));
            dc.DrawRectangle(cardBrush, cardPen, new Rect(middle.X - 15, middle.Y - 2, 30, 4));  // 30 px, same as the cards in the hopper
            dc.Pop();
            dc.Pop();
        }

        private static Point cupAt(double q)
        {
            var armAngle = pickAngle - 360 * q;
            var elbow = along(centre, armAngle, shoulderRadius + upperArmLength);
            return along(elbow, armAngle + bendAt(q), forearmLength);
        }

        /// <summary>
        /// How far the forearm is bent back from straight, in degrees, at each point in the arm's turn.
        /// Straight (0) at the pick, folded back (70) on the way round to the hopper.
        /// </summary>
        private static double bendAt(double q)
        {
            if (q < 0.08) return ease(0, 50, q / 0.08);                            // pull the card off the stack
            if (q < releaseAt) return 50;                                           // carry
            if (q < releaseAt + 0.08) return ease(50, 70, (q - releaseAt) / 0.08); // let go and fold away
            if (q < 0.85) return 70;                                                // folded
            return ease(70, 0, (q - 0.85) / 0.15);                                  // swing out to the hopper
        }

        private static double ease(double from, double to, double t)
        {
            t = Math.Max(0, Math.Min(1, t));
            return lerp(from, to, t * t * (3 - 2 * t));
        }

        private static double lerp(double from, double to, double t) => from + (to - from) * t;

        private static Point along(Point from, double degrees, double distance)
        {
            var radians = degrees * Math.PI / 180;
            return new Point(from.X + distance * Math.Cos(radians), from.Y + distance * Math.Sin(radians));
        }

        private static SolidColorBrush brush(string hex)
        {
            var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            b.Freeze();
            return b;
        }

        private static Pen frozen(Pen pen)
        {
            pen.Freeze();
            return pen;
        }
    }
}
