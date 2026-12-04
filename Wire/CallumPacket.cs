using System;
using System.Buffers.Binary;
using System.Text;

namespace Callum.Voice.Wire
{
    /// <summary>
    /// Callum wire protocol v2 — the byte layout the Go relay speaks.
    ///
    /// <code>
    /// [1B magic=0xCF][1B version=2][1B type][1B roomLen][room][1B peerLen][peer][payload]
    /// </code>
    ///
    /// The same framing is used on the UDP data plane and, once negotiated, as the
    /// payload of WebSocket binary frames, so a UDP peer and a WebSocket peer
    /// exchange byte-identical audio.
    /// </summary>
    public static class CallumProtocol
    {
        public const byte Magic = 0xCF;
        public const byte Version = 0x02;

        public const byte TypeHandshake = 0x01;
        public const byte TypeAudio = 0x02;
        public const byte TypeSpatial = 0x03;
        public const byte TypePing = 0x04;
        public const byte TypePong = 0x05;
        public const byte TypeBye = 0x06;
        public const byte TypeAck = 0x07;
        public const byte TypeError = 0x08;

        public const string CodecOpus = "opus";
        public const string CodecPcm16 = "pcm16";

        /// <summary>Audio payloads carry a sequence number so receivers can detect loss and run PLC.</summary>
        public const int SeqHeaderBytes = 4;

        /// <summary>
        /// Largest payload a v2 frame may carry. The cap is sized for the fallback
        /// rather than the preferred codec: a 60 ms frame at 48 kHz PCM is 5760 bytes,
        /// where an Opus packet never exceeds 1275. A cap sized for Opus alone drops
        /// every frame of a room that pinned PCM. Over-long payloads are refused, never
        /// truncated: cut a PCM frame in half and it plays as noise.
        /// </summary>
        public const int MaxPayloadBytes = 8192;

        /// <summary>
        /// Serialise a packet. Room and peer ids are UTF-8, clamped to the one byte
        /// length header, so an over-long identifier never fragments a datagram.
        /// </summary>
        public static byte[] Encode(byte type, string roomId, string peerId, ReadOnlySpan<byte> payload)
        {
            var room = ClampId(roomId, 255);
            var peer = ClampId(peerId, 255);
            var buf = new byte[3 + 1 + room.Length + 1 + peer.Length + payload.Length];

            buf[0] = Magic;
            buf[1] = Version;
            buf[2] = type;
            buf[3] = (byte)room.Length;
            Buffer.BlockCopy(room, 0, buf, 4, room.Length);

            int offset = 4 + room.Length;
            buf[offset] = (byte)peer.Length;
            Buffer.BlockCopy(peer, 0, buf, offset + 1, peer.Length);

            offset += 1 + peer.Length;
            payload.CopyTo(new Span<byte>(buf, offset, payload.Length));
            return buf;
        }

        /// <summary>Audio frame: sequence number plus the Opus (or PCM) payload.</summary>
        public static byte[] EncodeAudio(string roomId, string peerId, uint seq, ReadOnlySpan<byte> frame)
        {
            var payload = new byte[SeqHeaderBytes + frame.Length];
            BinaryPrimitives.WriteUInt32BigEndian(payload, seq);
            frame.CopyTo(new Span<byte>(payload, SeqHeaderBytes, frame.Length));
            return Encode(TypeAudio, roomId, peerId, payload);
        }

        public static bool IsV2(byte[] data)
            => data != null && data.Length >= 2 && data[0] == Magic && data[1] == Version;

        public static bool IsV2(ReadOnlySpan<byte> data)
            => data.Length >= 2 && data[0] == Magic && data[1] == Version;

        /// <summary>
        /// Parse a v2 packet. Returns false, without allocating, when the buffer
        /// is not a well-formed v2 frame.
        /// </summary>
        public static bool TryDecode(ReadOnlySpan<byte> data, out CallumPacket packet)
        {
            packet = default;
            if (!IsV2(data)) return false;
            if (data.Length < 5) return false;   // magic, version, type, roomLen, peerLen

            byte type = data[2];
            int roomLen = data[3];
            if (data.Length < 5 + roomLen) return false;

            var roomId = Encoding.UTF8.GetString(data.Slice(4, roomLen).ToArray());
            int peerLen = data[4 + roomLen];
            int peerStart = 5 + roomLen;
            if (data.Length < peerStart + peerLen) return false;

            var peerId = Encoding.UTF8.GetString(data.Slice(peerStart, peerLen).ToArray());
            var payload = data.Slice(peerStart + peerLen);
            if (payload.Length > MaxPayloadBytes) return false;

            packet = new CallumPacket(type, roomId, peerId, payload.ToArray());
            return true;
        }

        public static bool TryReadAudioSeq(ReadOnlySpan<byte> payload, out uint seq, out ReadOnlySpan<byte> frame)
        {
            seq = 0;
            frame = default;
            if (payload.Length < SeqHeaderBytes) return false;
            seq = BinaryPrimitives.ReadUInt32BigEndian(payload);
            frame = payload.Slice(SeqHeaderBytes);
            return true;
        }

        /// <summary>
        /// UTF-8 bytes, as the Go relay encodes them, so a room or peer id written
        /// in any script matches between clients. The length header is one byte, so
        /// an over-long id is clamped to <paramref name="max"/> on a code-point
        /// boundary: casting the length down would announce 300 bytes as 44 and
        /// split the frame, and a mid-character cut would corrupt the id.
        /// </summary>
        static byte[] ClampId(string value, int max)
        {
            if (string.IsNullOrEmpty(value)) return Array.Empty<byte>();
            var bytes = Encoding.UTF8.GetBytes(value);
            if (bytes.Length <= max) return bytes;

            int end = max;
            while (end > 0 && (bytes[end] & 0xC0) == 0x80) end--;
            var trimmed = new byte[end];
            Buffer.BlockCopy(bytes, 0, trimmed, 0, end);
            return trimmed;
        }
    }

    public readonly struct CallumPacket
    {
        public CallumPacket(byte type, string roomId, string peerId, byte[] payload)
        {
            Type = type;
            RoomId = roomId;
            PeerId = peerId;
            Payload = payload;
        }

        public byte Type { get; }
        public string RoomId { get; }
        public string PeerId { get; }
        public byte[] Payload { get; }
    }
}
