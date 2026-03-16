// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

using System;
using System.Collections.Generic;

namespace Rdp.Simple.Plugin.Server
{
    /// <summary>
    /// Reassembles DVC fragments using CHANNEL_FLAG_FIRST / CHANNEL_FLAG_LAST.
    /// 
    /// In file handle mode, ReadFile returns PDUs with a CHANNEL_PDU_HEADER:
    ///   - length (uint32): size of data following the header
    ///   - flags (uint32): contains CHANNEL_FLAG_FIRST, CHANNEL_FLAG_LAST
    ///   - payload: the actual data
    /// </summary>
    internal class DvcReassembler
    {
        private const int CHANNEL_PDU_HEADER_SIZE = 8; // sizeof(CHANNEL_PDU_HEADER)

        private readonly List<byte> _buffer = new List<byte>();
        private bool _hasStarted = false;

        /// <summary>
        /// Pushes a raw PDU from file handle ReadFile.
        /// Parses the CHANNEL_PDU_HEADER and reassembles fragments.
        /// Returns null if message is incomplete, or the full message when complete.
        /// </summary>
        /// <param name="data">Raw PDU data including CHANNEL_PDU_HEADER.</param>
        /// <param name="count">Number of bytes read.</param>
        /// <returns>Complete message bytes or null if incomplete.</returns>
        public byte[] PushRead(byte[] data, int count)
        {
            if (data == null || count < CHANNEL_PDU_HEADER_SIZE)
            {
                Console.WriteLine(string.Format("[DvcReassembler] Buffer too small for PDU header: {0} bytes", count));
                return null;
            }

            // Parse CHANNEL_PDU_HEADER
            // First 4 bytes: length (we don't actually need this, just use count)
            // Next 4 bytes: flags
            uint flags = BitConverter.ToUInt32(data, 4);

            // Payload starts after header
            int payloadOffset = CHANNEL_PDU_HEADER_SIZE;
            int payloadLength = count - CHANNEL_PDU_HEADER_SIZE;

            // Handle FIRST flag
            if ((flags & NativeMethods.CHANNEL_FLAG_FIRST) != 0)
            {
                if (_buffer.Count > 0)
                {
                    Console.WriteLine(string.Format("[DvcReassembler] CHANNEL_FLAG_FIRST with in-progress buffer, discarding {0} bytes", _buffer.Count));
                }
                _buffer.Clear();
                _hasStarted = true;
            }
            else if (!_hasStarted)
            {
                Console.WriteLine("[DvcReassembler] Fragment received without CHANNEL_FLAG_FIRST, discarding");
                return null;
            }

            // Add payload to buffer
            if (payloadLength > 0)
            {
                for (int i = 0; i < payloadLength; i++)
                {
                    _buffer.Add(data[payloadOffset + i]);
                }
            }

            // Handle LAST flag
            if ((flags & NativeMethods.CHANNEL_FLAG_LAST) != 0)
            {
                if (!_hasStarted)
                {
                    Console.WriteLine("[DvcReassembler] CHANNEL_FLAG_LAST without active buffer, discarding");
                    Reset();
                    return null;
                }

                byte[] result = _buffer.ToArray();
                _buffer.Clear();
                _hasStarted = false;
                return result;
            }

            // Message not complete yet
            return null;
        }

        /// <summary>
        /// Pushes fragment with flags (WTS API mode).
        /// Returns true if outMessage contains a complete reassembled message.
        /// </summary>
        public bool Push(byte[] payload, uint flags, out byte[] outMessage)
        {
            outMessage = new byte[0];

            // Handle FIRST flag
            if ((flags & NativeMethods.CHANNEL_FLAG_FIRST) != 0)
            {
                if (_buffer.Count > 0)
                {
                    Console.WriteLine(string.Format("[DvcReassembler] CHANNEL_FLAG_FIRST with in-progress buffer, discarding {0} bytes", _buffer.Count));
                }
                _buffer.Clear();
                _hasStarted = true;
            }
            else if (!_hasStarted)
            {
                // Middle or LAST fragment without FIRST
                Console.WriteLine(string.Format("[DvcReassembler] Fragment without CHANNEL_FLAG_FIRST (flags=0x{0:X}), discarding {1} bytes", flags, payload.Length));
                return false;
            }

            // Add payload to buffer
            if (payload != null && payload.Length > 0)
            {
                _buffer.AddRange(payload);
            }

            // Handle LAST flag
            if ((flags & NativeMethods.CHANNEL_FLAG_LAST) != 0)
            {
                if (!_hasStarted)
                {
                    Console.WriteLine("[DvcReassembler] CHANNEL_FLAG_LAST without active buffer, discarding");
                    Reset();
                    return false;
                }

                outMessage = _buffer.ToArray();
                _buffer.Clear();
                _hasStarted = false;
                return true;
            }

            return false;
        }

        /// <summary>
        /// Resets the reassembler state.
        /// </summary>
        public void Reset()
        {
            _buffer.Clear();
            _hasStarted = false;
        }
    }
}
