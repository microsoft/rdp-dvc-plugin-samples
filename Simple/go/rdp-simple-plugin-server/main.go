// Copyright (c) Microsoft Corporation.
// Licensed under the MIT License.

// Package main implements the RDP Simple Plugin Server.
//
// A server-side application that runs inside an RDP session and communicates
// with a Dynamic Virtual Channel (DVC) plugin. Uses WTS API mode for
// channel communication.
//
// KEY API DOCS:
//   - WTSVirtualChannelOpenEx / Read / Write / Close:
//     https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelopenex
//     https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelread
//     https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelwrite
//     https://learn.microsoft.com/windows/win32/api/wtsapi32/nf-wtsapi32-wtsvirtualchannelclose
package main

import (
	"encoding/binary"
	"errors"
	"fmt"
	"os"
	"os/signal"
	"strings"
	"sync"
	"sync/atomic"
	"syscall"
	"time"
	"unsafe"

	protocol "rdp-simple-plugin-protocol"

	"golang.org/x/sys/windows"
)

// -------------------------------------------------------------------------------------------------
// Constants
// -------------------------------------------------------------------------------------------------

const (
	WtsReadTimeout  = 250 * time.Millisecond // Short timeout for responsive shutdown
	PingInterval    = 1 * time.Second
	ChannelName     = "dvc::sample::simpleplugin"
	PingPayloadSize = 5 * 1024
	ReadBufferSize  = 4096
	MaxWriteQueue   = 100
)

// WTS API constants
const (
	WTS_CURRENT_SESSION        = 0xFFFFFFFF
	WTS_CHANNEL_OPTION_DYNAMIC = 0x00000001
	WTSVirtualFileHandle       = 1 // WTS_VIRTUAL_CLASS.WTSVirtualFileHandle
)

// Channel PDU flags (from pchannel.h in Windows SDK)
const (
	CHANNEL_FLAG_FIRST = 0x01
	CHANNEL_FLAG_LAST  = 0x02
)

// PDU header size: CHANNEL_PDU_HEADER from pchannel.h (Windows SDK)
// Format: [Length:u32][Flags:u32] in little-endian (8 bytes total)
const pduHeaderSize = 8

// Maximum PDU payload size to prevent unbounded buffer growth from corrupted headers.
// Uses protocol.MaxFrameSize + 1024 bytes safety margin for future header expansion.
const maxPduPayload = protocol.MaxFrameSize + 1024

var (
	wtsapi32                    = windows.NewLazySystemDLL("wtsapi32.dll")
	procWTSVirtualChannelOpenEx = wtsapi32.NewProc("WTSVirtualChannelOpenEx")
	procWTSVirtualChannelClose  = wtsapi32.NewProc("WTSVirtualChannelClose")
	procWTSVirtualChannelRead   = wtsapi32.NewProc("WTSVirtualChannelRead")
	procWTSVirtualChannelWrite  = wtsapi32.NewProc("WTSVirtualChannelWrite")
	procWTSVirtualChannelQuery  = wtsapi32.NewProc("WTSVirtualChannelQuery")
	procWTSFreeMemory           = wtsapi32.NewProc("WTSFreeMemory")
)

// -------------------------------------------------------------------------------------------------
// WTS API wrappers
// -------------------------------------------------------------------------------------------------

var errEmptyReadBuf = errors.New("WTSVirtualChannelRead: buffer is empty")

// errnoErr normalizes syscall errors: returns nil on success, or the actual error on failure.
// With Proc.Call, err is often syscall.Errno(0) even on success.
func errnoErr(ret uintptr, err error) error {
	if ret != 0 {
		return nil
	}
	if err == syscall.Errno(0) {
		return windows.GetLastError()
	}
	return err
}

// WTSVirtualChannelOpenEx opens a dynamic virtual channel.
func WTSVirtualChannelOpenEx(sessionID uint32, channelName string, flags uint32) (windows.Handle, error) {
	channelNameBytes := append([]byte(channelName), 0)
	ret, _, err := procWTSVirtualChannelOpenEx.Call(
		uintptr(sessionID),
		uintptr(unsafe.Pointer(&channelNameBytes[0])),
		uintptr(flags),
	)
	if e := errnoErr(ret, err); e != nil {
		return 0, e
	}
	return windows.Handle(ret), nil
}

// WTSVirtualChannelClose closes a virtual channel.
func WTSVirtualChannelClose(handle windows.Handle) error {
	ret, _, err := procWTSVirtualChannelClose.Call(uintptr(handle))
	return errnoErr(ret, err)
}

// WTSVirtualChannelRead reads from a virtual channel.
// Returns (0, nil) on timeout (no data available within timeout period).
func WTSVirtualChannelRead(handle windows.Handle, buffer []byte, timeout time.Duration) (int, error) {
	if len(buffer) == 0 {
		return 0, errEmptyReadBuf
	}
	var bytesRead uint32
	timeoutMs := uint32(timeout.Milliseconds())
	ret, _, callErr := procWTSVirtualChannelRead.Call(
		uintptr(handle),
		uintptr(timeoutMs),
		uintptr(unsafe.Pointer(&buffer[0])),
		uintptr(len(buffer)),
		uintptr(unsafe.Pointer(&bytesRead)),
	)
	if ret != 0 {
		return int(bytesRead), nil
	}

	// Normalize common "timeout/no data yet" and shutdown-related cases.
	if errno, ok := callErr.(syscall.Errno); ok {
		switch errno {
		case windows.ERROR_IO_INCOMPLETE, windows.ERROR_TIMEOUT:
			return 0, nil
		case windows.ERROR_INVALID_HANDLE, windows.ERROR_OPERATION_ABORTED:
			// These occur during shutdown when the channel is closed
			return 0, nil
		}
	}

	// If the callErr is Errno(0), fetch last error.
	if callErr == syscall.Errno(0) {
		callErr = windows.GetLastError()
	}
	return 0, callErr
}

// WTSVirtualChannelWrite writes to a virtual channel.
func WTSVirtualChannelWrite(handle windows.Handle, data []byte) (int, error) {
	if len(data) == 0 {
		return 0, nil // Nothing to write
	}
	var bytesWritten uint32
	ret, _, err := procWTSVirtualChannelWrite.Call(
		uintptr(handle),
		uintptr(unsafe.Pointer(&data[0])),
		uintptr(len(data)),
		uintptr(unsafe.Pointer(&bytesWritten)),
	)
	if e := errnoErr(ret, err); e != nil {
		return 0, e
	}
	return int(bytesWritten), nil
}

// WTSVirtualChannelQuery retrieves information about a channel (used to get file handle for overlapped I/O).
func WTSVirtualChannelQuery(handle windows.Handle, virtualClass uint32) (uintptr, uint32, error) {
	var buf uintptr
	var bytes uint32
	ret, _, err := procWTSVirtualChannelQuery.Call(
		uintptr(handle),
		uintptr(virtualClass),
		uintptr(unsafe.Pointer(&buf)),
		uintptr(unsafe.Pointer(&bytes)),
	)
	if e := errnoErr(ret, err); e != nil {
		return 0, 0, e
	}
	return buf, bytes, nil
}

// WTSFreeMemory frees buffers returned by WTSVirtualChannelQuery.
func WTSFreeMemory(ptr uintptr) {
	procWTSFreeMemory.Call(ptr)
}

// -------------------------------------------------------------------------------------------------
// Helpers
// -------------------------------------------------------------------------------------------------

// Log prints a message with the SimpleServer prefix.
func Log(format string, args ...interface{}) {
	msg := fmt.Sprintf(format, args...)
	fmt.Printf("[SimpleServer] %s\n", msg)
}

// -------------------------------------------------------------------------------------------------
// DvcReassembler - Reassembles fragments using CHANNEL_FLAG_FIRST / CHANNEL_FLAG_LAST
// -------------------------------------------------------------------------------------------------

type DvcReassembler struct {
	buffer []byte
	active bool // true if we've seen FIRST but not yet LAST
}

func NewDvcReassembler() *DvcReassembler {
	return &DvcReassembler{
		buffer: make([]byte, 0, ReadBufferSize),
	}
}

// PushRead processes a single PDU from WTSVirtualChannelRead.
// Each read returns exactly one PDU with header [length:u32][flags:u32][payload...].
// We use the actual buffer length (cb from the API) rather than the length field,
// matching the C++ reference implementation behavior.
// Returns a complete reassembled message when LAST flag is seen, or nil if more data needed.
func (r *DvcReassembler) PushRead(buf []byte) []byte {
	if len(buf) < pduHeaderSize {
		Log("Buffer too small for PDU header: %d bytes", len(buf))
		return nil
	}

	// Parse CHANNEL_PDU_HEADER: skip length field (bytes 0-3), read flags (bytes 4-7)
	// The length field is informational; we use actual buffer size from the API.
	flags := binary.LittleEndian.Uint32(buf[4:8])

	// Payload is everything after the 8-byte header
	payload := buf[pduHeaderSize:]

	if (flags & CHANNEL_FLAG_FIRST) != 0 {
		if len(r.buffer) > 0 {
			Log("CHANNEL_FLAG_FIRST with in-progress buffer, discarding %d bytes", len(r.buffer))
		}
		r.buffer = r.buffer[:0]
		r.active = true
	} else if !r.active {
		Log("Fragment received without CHANNEL_FLAG_FIRST, discarding")
		return nil
	}

	// Guard against "infinite message" - sender streams PDUs without ever sending LAST
	if len(r.buffer)+len(payload) > maxPduPayload {
		Log("Reassembled message too large (%d bytes), resetting", len(r.buffer)+len(payload))
		r.Reset()
		return nil
	}

	if len(payload) > 0 {
		r.buffer = append(r.buffer, payload...)
	}

	if (flags & CHANNEL_FLAG_LAST) != 0 {
		if !r.active {
			Log("CHANNEL_FLAG_LAST without active buffer, discarding")
			r.Reset()
			return nil
		}
		// Return a copy of the complete message
		result := make([]byte, len(r.buffer))
		copy(result, r.buffer)
		r.buffer = r.buffer[:0]
		r.active = false
		return result
	}

	return nil
}

func (r *DvcReassembler) Reset() {
	r.buffer = r.buffer[:0]
	r.active = false
}

// -------------------------------------------------------------------------------------------------
// SimpleServer
// -------------------------------------------------------------------------------------------------

type SimpleServer struct {
	channel     windows.Handle
	file        windows.Handle
	readEvent   windows.Handle
	writeEvent  windows.Handle
	channelMu   sync.RWMutex // Protects channel access for clean shutdown
	stop        atomic.Bool
	stopCh      chan struct{}
	useFileMode bool
	sequence    uint32
	reassembler *DvcReassembler
	readBuf     []byte // Reusable read buffer
	sendBuf     []byte // Reusable send buffer
	writeQueue  chan []byte
}

func NewSimpleServer(useFileMode bool) *SimpleServer {
	return &SimpleServer{
		stopCh:      make(chan struct{}),
		sequence:    1,
		reassembler: NewDvcReassembler(),
		readBuf:     make([]byte, ReadBufferSize),
		sendBuf:     make([]byte, 0, protocol.FrameHeaderSize+protocol.MessageHeaderSize+PingPayloadSize),
		writeQueue:  make(chan []byte, MaxWriteQueue),
		useFileMode: useFileMode,
	}
}

func (s *SimpleServer) Run() int {
	Log("Starting. PID=%d", os.Getpid())

	if !s.OpenChannel() {
		Log("Failed to open channel. Exiting.")
		return 1
	}
	defer s.CloseChannel()

	Log("Channel opened successfully. Starting communication...")

	if s.useFileMode {
		s.RunFileHandleMode()
	} else {
		s.RunWtsMode()
	}

	Log("Exit.")
	return 0
}

func (s *SimpleServer) OpenChannel() bool {
	Log("Opening DVC '%s' mode=%s", ChannelName, func() string {
		if s.useFileMode {
			return "filehandle"
		}
		return "wts"
	}())

	handle, err := WTSVirtualChannelOpenEx(WTS_CURRENT_SESSION, ChannelName, WTS_CHANNEL_OPTION_DYNAMIC)
	if err != nil {
		Log("WTSVirtualChannelOpenEx failed: %v", err)
		return false
	}

	s.channelMu.Lock()
	s.channel = handle
	s.channelMu.Unlock()

	if s.useFileMode {
		buf, bytes, qErr := WTSVirtualChannelQuery(handle, WTSVirtualFileHandle)
		if qErr != nil {
			Log("WTSVirtualChannelQuery(WTSVirtualFileHandle) failed: %v", qErr)
			s.CloseChannel()
			return false
		}
		defer WTSFreeMemory(buf)
		if bytes != uint32(unsafe.Sizeof(handle)) {
			Log("WTSVirtualChannelQuery unexpected size: %d", bytes)
			s.CloseChannel()
			return false
		}
		s.file = *(*windows.Handle)(unsafe.Pointer(buf))

		readEvt, errEvt := windows.CreateEvent(nil, 1, 0, nil)
		if errEvt != nil {
			Log("CreateEvent(read) failed: %v", errEvt)
			s.CloseChannel()
			return false
		}
		writeEvt, errEvt := windows.CreateEvent(nil, 1, 0, nil)
		if errEvt != nil {
			Log("CreateEvent(write) failed: %v", errEvt)
			s.CloseChannel()
			return false
		}
		s.readEvent = readEvt
		s.writeEvent = writeEvt
		Log("File-handle mode activated")
	} else {
		Log("WTS API mode activated")
	}

	return true
}

func (s *SimpleServer) CloseChannel() {
	s.channelMu.Lock()
	defer s.channelMu.Unlock()
	if s.channel != 0 {
		if err := WTSVirtualChannelClose(s.channel); err != nil {
			Log("WTSVirtualChannelClose failed: %v", err)
		}
		s.channel = 0
		Log("Channel closed")
	}
	if s.file != 0 {
		_ = windows.CloseHandle(s.file)
		s.file = 0
	}
	if s.readEvent != 0 {
		_ = windows.CloseHandle(s.readEvent)
		s.readEvent = 0
	}
	if s.writeEvent != 0 {
		_ = windows.CloseHandle(s.writeEvent)
		s.writeEvent = 0
	}
}

func (s *SimpleServer) getChannel() windows.Handle {
	s.channelMu.RLock()
	defer s.channelMu.RUnlock()
	return s.channel
}

func (s *SimpleServer) BuildPingFrame(seq uint32) []byte {
	msg := protocol.CreateMessageNow(seq, PingPayloadSize)
	buf, err := protocol.AppendFramed(s.sendBuf[:0], msg)
	if err != nil {
		return nil
	}
	s.sendBuf = buf
	return s.sendBuf
}

func (s *SimpleServer) RunWtsMode() {
	Log("Entering WTS ping/echo loop (Ctrl+C to exit)...")

	ticker := time.NewTicker(PingInterval)
	defer ticker.Stop()

	// Do initial ping immediately (but respect early stop)
	if s.stop.Load() {
		return
	}
	if !s.pingOnce() {
		return
	}

	for {
		select {
		case <-s.stopCh:
			return
		case <-ticker.C:
			if !s.pingOnce() {
				return
			}
		}
	}
}

// ----------------------------- File-handle mode (OVERLAPPED) -----------------------------

func (s *SimpleServer) RunFileHandleMode() {
	Log("Entering file-handle mode (Ctrl+C to exit)...")

	if s.file == 0 || s.readEvent == 0 || s.writeEvent == 0 {
		Log("File-handle prerequisites missing")
		return
	}

	var wg sync.WaitGroup
	wg.Add(2)

	go func() {
		defer wg.Done()
		s.fileReadLoop()
	}()

	go func() {
		defer wg.Done()
		s.fileWriteLoop()
	}()

	ticker := time.NewTicker(PingInterval)
	defer ticker.Stop()

	if s.stop.Load() {
		return
	}

	// initial ping
	seq := s.sequence
	s.sequence++
	s.enqueuePing(seq)

	for {
		select {
		case <-s.stopCh:
			wg.Wait()
			return
		case <-ticker.C:
			seq := s.sequence
			s.sequence++
			s.enqueuePing(seq)
		}
	}
}

func (s *SimpleServer) enqueuePing(seq uint32) {
	framed := s.BuildPingFrame(seq)
	if len(framed) == 0 {
		Log("Failed to build ping frame")
		return
	}
	select {
	case s.writeQueue <- framed:
		Log("Queued ping seq=%d", seq)
	default:
		Log("Write queue full, dropping ping seq=%d", seq)
	}
}

func (s *SimpleServer) fileReadLoop() {
	Log("Read loop started")
	buf := make([]byte, ReadBufferSize)

	for !s.stop.Load() {
		if s.file == 0 {
			break
		}

		if s.readEvent == 0 {
			break
		}

		if err := windows.ResetEvent(s.readEvent); err != nil {
			Log("ResetEvent(read) failed: %v", err)
			break
		}

		var n uint32
		ov := windows.Overlapped{HEvent: s.readEvent}

		err := windows.ReadFile(s.file, buf, &n, &ov)
		if err != nil {
			if errors.Is(err, windows.ERROR_IO_PENDING) {
				err = windows.GetOverlappedResult(s.file, &ov, &n, true)
			}
			if err != nil {
				if errors.Is(err, windows.ERROR_OPERATION_ABORTED) || errors.Is(err, windows.ERROR_BROKEN_PIPE) || errors.Is(err, windows.ERROR_PIPE_NOT_CONNECTED) {
					Log("Read loop: channel closed")
					break
				}
				Log("ReadFile failed: %v", err)
				break
			}
		}

		if n == 0 {
			Log("Channel closed (read 0)")
			break
		}

		if full := s.reassembler.PushRead(buf[:n]); full != nil {
			s.HandleReceivedPayload(full)
		}
	}

	Log("Read loop exited")
}

func (s *SimpleServer) fileWriteLoop() {
	Log("Write loop started")
	for {
		select {
		case <-s.stopCh:
			Log("Write loop stopping")
			return
		case data := <-s.writeQueue:
			if s.file == 0 {
				return
			}

			if s.writeEvent == 0 {
				return
			}

			if err := windows.ResetEvent(s.writeEvent); err != nil {
				Log("ResetEvent(write) failed: %v", err)
				return
			}

			var n uint32
			ov := windows.Overlapped{HEvent: s.writeEvent}
			err := windows.WriteFile(s.file, data, &n, &ov)
			if err != nil {
				if errors.Is(err, windows.ERROR_IO_PENDING) {
					err = windows.GetOverlappedResult(s.file, &ov, &n, true)
				}
				if err != nil {
					if errors.Is(err, windows.ERROR_OPERATION_ABORTED) || errors.Is(err, windows.ERROR_BROKEN_PIPE) || errors.Is(err, windows.ERROR_PIPE_NOT_CONNECTED) {
						Log("Write loop: channel closed")
						return
					}
					Log("WriteFile failed: %v", err)
					return
				}
			}
		}
	}
}

func (s *SimpleServer) pingOnce() bool {
	ch := s.getChannel()
	if ch == 0 {
		Log("Channel closed, exiting.")
		return false
	}

	// Send ping
	seq := s.sequence
	s.sequence++

	framed := s.BuildPingFrame(seq)
	if len(framed) == 0 {
		Log("Failed to build ping frame")
		return false
	}

	_, err := WTSVirtualChannelWrite(ch, framed)
	if err != nil {
		if s.stop.Load() {
			return false // Expected during shutdown
		}
		Log("WTSVirtualChannelWrite failed: %v", err)
		return false
	}

	Log("Sent ping seq=%d, size=%d", seq, len(framed))

	// Read response (may require multiple reads for fragmented data)
	s.reassembler.Reset()

	for {
		if s.stop.Load() {
			return false
		}

		ch = s.getChannel()
		if ch == 0 {
			return false
		}

		cb, err := WTSVirtualChannelRead(ch, s.readBuf, WtsReadTimeout)
		if err != nil {
			if s.stop.Load() {
				return false // Expected during shutdown
			}
			Log("WTSVirtualChannelRead failed: %v", err)
			return false
		}

		if cb == 0 {
			// Timeout with no data - check if stopped, otherwise retry
			continue
		}

		// Each WTSVirtualChannelRead returns exactly one PDU with header
		if full := s.reassembler.PushRead(s.readBuf[:cb]); full != nil {
			s.HandleReceivedPayload(full)
			return true
		}
	}
}

func (s *SimpleServer) HandleReceivedPayload(data []byte) {
	// Use ParseFramedView for zero-copy parsing (msg.Payload references data directly).
	// Safe here since we only read msg fields for logging and don't retain them.
	msg, _, err := protocol.ParseFramedView(data)
	if err != nil {
		Log("Failed to parse received message: %v", err)
		return
	}

	now := protocol.TimeToTicks(time.Now())
	var rttTicks uint64
	if now > msg.UtcTicks {
		rttTicks = now - msg.UtcTicks
	}
	rttMs := float64(rttTicks) / 10000.0

	Log("Received echo seq=%d, payload=%d bytes, RTT=%.2f ms",
		msg.SequenceNumber, len(msg.Payload), rttMs)
}

func (s *SimpleServer) RequestStop() {
	if !s.stop.CompareAndSwap(false, true) {
		return
	}
	close(s.stopCh)

	// Close channel to unblock any stuck read (without re-logging via CloseChannel)
	s.channelMu.Lock()
	ch := s.channel
	s.channel = 0
	s.channelMu.Unlock()

	if ch != 0 {
		_ = WTSVirtualChannelClose(ch)
	}
	if s.file != 0 {
		_ = windows.CancelIoEx(s.file, nil)
	}
}

func main() {
	args := os.Args[1:]
	var help bool
	var fileHandle bool
	var unknown []string

	normalize := func(arg string) string {
		if strings.HasPrefix(arg, "/") || strings.HasPrefix(arg, "-") {
			arg = arg[1:]
		}
		return strings.ToLower(arg)
	}

	for _, arg := range args {
		switch normalize(arg) {
		case "help", "h", "?":
			help = true
		case "filehandle", "f":
			fileHandle = true
		default:
			unknown = append(unknown, arg)
		}
	}

	if help {
		fmt.Println("RDP Simple Plugin Server - Go Implementation")
		fmt.Println()
		fmt.Println("Usage: rdp-simple-plugin-server-go [options]")
		fmt.Println()
		fmt.Println("Options:")
		fmt.Println("  /help, /h, /?     Show this help message")
		fmt.Println("  /filehandle, /f   Use file-handle (OVERLAPPED) mode")
		fmt.Println()
		fmt.Println("This server runs inside an RDP session and communicates with the")
		fmt.Println("DVC plugin client via the WTS Virtual Channel API.")
		fmt.Println()
		fmt.Println("Channel name:", ChannelName)
		os.Exit(0)
	}
	if len(unknown) > 0 {
		fmt.Printf("Unknown arguments: %s\n", strings.Join(unknown, ", "))
		fmt.Println("Use /help to see available options.")
		os.Exit(2)
	}

	// Set up signal handling
	server := NewSimpleServer(fileHandle)

	sigChan := make(chan os.Signal, 1)
	signal.Notify(sigChan, os.Interrupt, syscall.SIGTERM)
	defer signal.Stop(sigChan)

	go func() {
		<-sigChan
		Log("Received shutdown signal")
		server.RequestStop()
	}()

	os.Exit(server.Run())
}
