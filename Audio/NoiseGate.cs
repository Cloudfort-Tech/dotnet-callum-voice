using System;

namespace Callum.Voice.Audio
{
    /// <summary>
    /// Microphone-side noise gate with an adaptive noise-floor estimate.
    /// Silence is dropped before it reaches the network, which is also what makes
    /// Opus DTX cheap: the peer's decoder conceals the gap instead of receiving it.
    /// </summary>
    public sealed class NoiseGate
    {
        /// <summary>RMS (0..1) a frame must exceed to be transmitted.</summary>
        public double Threshold { get; set; } = 0.012;

        /// <summary>Keep transmitting this long after the last loud frame so word ends are not clipped.</summary>
        public TimeSpan Hangover { get; set; } = TimeSpan.FromMilliseconds(220);

        /// <summary>Frames below the floor are scaled down instead of hard-muted (0 = mute).</summary>
        public double Attenuation { get; set; } = 0.0;

        public bool Enabled { get; set; } = true;

        double _noiseFloor;
        DateTime _openUntil = DateTime.MinValue;

        /// <summary>Measured level of the last frame, useful for a transmit indicator.</summary>
        public double LastLevel { get; private set; }

        /// <summary>
        /// Decide whether a capture buffer should be sent. The noise floor tracks
        /// quiet frames quickly and loud frames slowly, so a room that becomes
        /// noisy does not open the gate by itself.
        /// </summary>
        public bool ShouldTransmit(short[] samples, int count)
        {
            double rms = Rms(samples, count);
            LastLevel = rms;
            if (!Enabled) return true;

            double gate = Math.Max(Threshold, _noiseFloor * 2.0);

            if (rms >= gate)
            {
                _openUntil = DateTime.UtcNow.Add(Hangover);
                return true;
            }

            if (DateTime.UtcNow < _openUntil)
            {
                return true;
            }

            // Learn the room's floor only while closed, otherwise speech would
            // raise the threshold and cut off the speaker.
            _noiseFloor = _noiseFloor == 0 ? rms * 0.5 : _noiseFloor * 0.98 + rms * 0.02;
            return false;
        }

        /// <summary>Soft-attenuate a frame that passes the gate (used when a mute would be audible).</summary>
        public void ApplyAttenuation(short[] samples, int count)
        {
            if (Attenuation <= 0 || Attenuation >= 1) return;
            float gain = (float)Attenuation;
            for (int i = 0; i < count; i++) samples[i] = (short)(samples[i] * gain);
        }

        public static double Rms(short[] samples, int count)
        {
            if (samples == null || count == 0) return 0;
            double sum = 0;
            for (int i = 0; i < count; i++)
            {
                double s = samples[i] / 32768.0;
                sum += s * s;
            }
            return Math.Sqrt(sum / count);
        }
    }

    /// <summary>
    /// Turns a 3D position into per-peer playback gains, which is how spatial
    /// audio is rendered without forcing every platform engine to own a 3D mixer:
    /// the SDK computes distance attenuation and azimuth panning, the engine
    /// applies them (Unity does it with a real 3D AudioSource instead).
    /// </summary>
    public readonly struct SpatialGains
    {
        public SpatialGains(float left, float right, float distance)
        {
            Left = left;
            Right = right;
            Distance = distance;
        }

        public float Left { get; }
        public float Right { get; }
        public float Distance { get; }
    }

    public sealed class SpatialField
    {
        public float MinDistance { get; set; } = 1f;
        public float MaxDistance { get; set; } = 60f;

        public float X { get; set; }
        public float Y { get; set; }
        public float Z { get; set; }

        /// <summary>Listener heading in radians; 0 looks down +Z.</summary>
        public float YawRadians { get; set; }

        public SpatialGains GainsFor(float px, float py, float pz, float sourceGain = 1f)
        {
            float dx = px - X;
            float dy = py - Y;
            float dz = pz - Z;
            float dist = Math.Max(MinDistance, (float)Math.Sqrt(dx * dx + dy * dy + dz * dz));

            float falloff = Math.Clamp(1f - (dist - MinDistance) / Math.Max(0.001f, MaxDistance - MinDistance), 0f, 1f);

            // Equal-power pan from the azimuth relative to where the listener looks.
            float forward = dx * (float)Math.Sin(YawRadians) + dz * (float)Math.Cos(YawRadians);
            float right = dx * (float)Math.Cos(YawRadians) - dz * (float)Math.Sin(YawRadians);
            float azimuth = (float)Math.Atan2(right, Math.Abs(forward) < 1e-4f ? 1e-4f : forward);
            float t = Math.Clamp(0.5f + azimuth / (float)Math.PI * 0.5f, 0f, 1f);

            float master = falloff * Math.Clamp(sourceGain, 0f, 2f);
            return new SpatialGains(
                master * (float)Math.Cos(t * Math.PI * 0.5),
                master * (float)Math.Sin(t * Math.PI * 0.5),
                dist);
        }
    }
}
