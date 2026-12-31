using System;
using System.Collections.Generic;
using Concentus;
using Concentus.Enums;
using Concentus.Structs;

namespace Callum.Voice.Codec
{
    /// <summary>
    /// Opus encode pipeline: turns arbitrary microphone buffers into 20 ms
    /// wideband frames with in-band forward error correction enabled, so the
    /// receiver can reconstruct a lost packet from the previous one.
    /// </summary>
    public sealed class OpusEncoderPipeline : IDisposable
    {
        /// <summary>Largest Opus packet libopus can produce (1275 bytes per TOC frame).</summary>
        public const int MaxPacketBytes = 1275;

        readonly OpusEncoder _encoder;
        readonly short[] _pending;
        readonly byte[] _scratch = new byte[MaxPacketBytes];
        int _pendingCount;

        public int SampleRate { get; }
        public int FrameSamples { get; }
        public int FrameMilliseconds { get; }

        public OpusEncoderPipeline(int sampleRate = 48000, int frameMilliseconds = 20,
                                   int bitrateBitsPerSecond = 24000, bool inbandFec = true,
                                   int expectedPacketLossPercent = 15, bool dtx = true, int complexity = 10)
        {
            if (sampleRate != 8000 && sampleRate != 12000 && sampleRate != 16000 &&
                sampleRate != 24000 && sampleRate != 48000)
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "Opus supports 8/12/16/24/48 kHz");
            if (frameMilliseconds != 20 && frameMilliseconds != 40 && frameMilliseconds != 60)
                throw new ArgumentOutOfRangeException(nameof(frameMilliseconds), "Opus frames are 20, 40 or 60 ms");

            SampleRate = sampleRate;
            FrameMilliseconds = frameMilliseconds;
            FrameSamples = sampleRate / 1000 * frameMilliseconds;

            _encoder = new OpusEncoder(sampleRate, 1, OpusApplication.OPUS_APPLICATION_VOIP);
            _encoder.Bitrate = bitrateBitsPerSecond;
            _encoder.UseVBR = true;
            _encoder.Complexity = Math.Clamp(complexity, 0, 10);
            // FEC only means something together with a declared loss expectation,
            // and it needs the codec to stay in VoIP/speech mode.
            _encoder.UseInbandFEC = inbandFec;
            _encoder.PacketLossPercent = Math.Clamp(expectedPacketLossPercent, 0, 100);
            _encoder.UseDTX = dtx;
            _encoder.SignalType = OpusSignal.OPUS_SIGNAL_VOICE;

            _pending = new short[FrameSamples * 4];
        }

        /// <summary>
        /// Queue PCM samples; <paramref name="onFrame"/> receives each complete Opus frame.
        /// A partial trailing frame is held for the next buffer, which is what keeps
        /// the 20 ms cadence stable across arbitrary capture sizes.
        /// </summary>
        public void Encode(short[] pcm, int count, Action<ArraySegment<byte>> onFrame)
        {
            if (pcm == null) throw new ArgumentNullException(nameof(pcm));
            int index = 0;

            while (index < count)
            {
                if (_pendingCount > 0)
                {
                    int fill = Math.Min(FrameSamples - _pendingCount, count - index);
                    Array.Copy(pcm, index, _pending, _pendingCount, fill);
                    _pendingCount += fill;
                    index += fill;
                    if (_pendingCount < FrameSamples) break;

                    EmitFrame(onFrame);
                    _pendingCount = 0;
                }
                else
                {
                    int remaining = count - index;
                    if (remaining >= FrameSamples)
                    {
                        Array.Copy(pcm, index, _pending, 0, FrameSamples);
                        index += FrameSamples;
                        EmitFrame(onFrame);
                    }
                    else
                    {
                        Array.Copy(pcm, index, _pending, 0, remaining);
                        _pendingCount = remaining;
                        index = count;
                    }
                }
            }
        }

        /// <summary>Bitrate in bits/s, adjustable at runtime (e.g. by a congestion controller).</summary>
        public int Bitrate
        {
            get => _encoder.Bitrate;
            set => _encoder.Bitrate = Math.Clamp(value, 6000, 512000);
        }

        void EmitFrame(Action<ArraySegment<byte>> onFrame)
        {
            int written = _encoder.Encode(_pending, 0, FrameSamples, _scratch, 0, MaxPacketBytes);
            if (written <= 0) return;

            // Copy out: the callback may keep the frame until it hits the wire.
            var copy = new byte[written];
            Array.Copy(_scratch, copy, written);
            onFrame(new ArraySegment<byte>(copy, 0, written));
        }

        public void Dispose()
        {
            // Concentus codecs hold only managed state, so there is nothing to release.
            // managed state only
        }
    }

    /// <summary>
    /// One receive stream. Keeping a decoder per peer is what makes packet-loss
    /// concealment correct: a gap is concealed against that peer's own history,
    /// and the Opus FEC payload of the following packet is read to rebuild it.
    /// </summary>
    public sealed class OpusFrameDecoder : IDisposable
    {
        const int MaxConcealedFrames = 3;

        /// <summary>libopus convention: one decode call may yield up to 120 ms of audio.</summary>
        const int MaxFrameSamples = 5760;

        readonly OpusDecoder _decoder;
        readonly short[] _pcm;
        uint? _lastSeq;

        public int FrameSamples { get; }

        /// <summary>Gap frames the decoder filled, from FEC where the sender carried it.</summary>
        public long ConcealedFrames { get; private set; }

        /// <summary>Sequence numbers that never arrived on this stream.</summary>
        public long LostFrames { get; private set; }

        /// <summary>
        /// Packets that reached the codec and could not be decoded at all. Counted, not
        /// thrown: an unreadable packet is one gap in a stream, and letting it escape the
        /// decode call would end the whole receive path instead of one frame of it.
        /// </summary>
        public long RejectedPackets { get; private set; }

        public OpusFrameDecoder(int sampleRate = 48000, int frameMilliseconds = 20)
        {
            FrameSamples = sampleRate / 1000 * frameMilliseconds;
            _decoder = new OpusDecoder(sampleRate, 1);
            _pcm = new short[MaxFrameSamples];
        }

        /// <summary>
        /// Decode one frame. Returns the PCM to play, including any concealed
        /// audio generated for packets that arrived out of order or not at all.
        /// </summary>
        public short[] Decode(uint seq, byte[] payload, int offset, int count)
        {
            var output = new List<short>();

            if (_lastSeq.HasValue && seq > _lastSeq.Value + 1)
            {
                int lost = (int)(seq - _lastSeq.Value - 1);
                LostFrames += lost;

                for (int i = 0; i < Math.Min(lost, MaxConcealedFrames); i++)
                {
                    // The first missing frame is pulled out of the packet that just
                    // arrived through the decoder's FEC path — that is the redundancy
                    // the encoder was asked to carry. The rest is plain concealment, and
                    // a long outage stops at the cap: seconds of synthesised audio sounds
                    // worse than one acknowledged gap.
                    int produced = i == 0 ? DecodeFec(payload, offset, count) : Conceal();
                    if (produced > 0) ConcealedFrames++;
                    output.AddRange(ToSampleArray(_pcm, produced));
                }
            }

            // Capacity, not FrameSamples: a peer may negotiate 40 or 60 ms frames, and
            // asking for one 20 ms frame out of that packet throws the rest away.
            try
            {
                int samples = _decoder.Decode(payload, offset, count, _pcm, 0, _pcm.Length, false);
                output.AddRange(ToSampleArray(_pcm, samples));
            }
            catch (OpusException)
            {
                // One packet the codec cannot read, not one dead session: the sequence
                // number still advances so the sender's stream is not misread as lost.
                RejectedPackets++;
            }

            _lastSeq = seq;
            return output.ToArray();
        }

        /// <summary>
        /// Ask the codec for a frame of comfort audio to cover a gap. A decoder with no
        /// history refuses rather than returning nothing, so it is counted as a gap that
        /// stayed open.
        /// </summary>
        int Conceal()
        {
            try
            {
                return _decoder.Decode(null, 0, 0, _pcm, 0, FrameSamples, false);
            }
            catch (OpusException)
            {
                return 0;
            }
        }

        /// <summary>
        /// Ask the arriving packet for the frame before it. A packet that carries no
        /// redundancy makes libopus fail rather than return nothing, and that is the
        /// ordinary case when the sender had FEC off, so it is not an error here.
        /// </summary>
        int DecodeFec(byte[] payload, int offset, int count)
        {
            try
            {
                return _decoder.Decode(payload, offset, count, _pcm, 0, FrameSamples, true);
            }
            catch (OpusException)
            {
                return 0;
            }
        }

        /// <summary>Residual samples left from the last decode (variable frame sizes).</summary>
        static IEnumerable<short> ToSampleArray(short[] buffer, int count)
        {
            for (int i = 0; i < count; i++) yield return buffer[i];
        }

        public void Reset() => _lastSeq = null;

        public void Dispose()
        {
            // managed state only
        }
    }
}
