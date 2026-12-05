using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace FolderLens;

internal sealed partial class AppTrafficSource
{
    private static readonly Guid NetworkProvider = new("7dd42a49-5329-4832-8dfd-43d979153a88");
    private static ReadOnlySpan<ushort> NetworkIds => [10, 11, 26, 27, 42, 43, 58, 59];
    internal enum NetworkEvent { Ignore, Invalid, Traffic }

    internal static NetworkEvent DecodeNetworkEvent(ushort id, byte version, ReadOnlySpan<byte> data,
        out int pid, out uint bytes, out bool upload)
    {
        // Microsoft-Windows-Kernel-Network manifest (both address families, TCP and UDP).
        // SEND, RECV, SENDUDP, RECVUDP, v0: first two fields are UInt32 PID and UInt32 size.
        // Never use EVENT_HEADER.ProcessId, which may be the kernel/callback context.
        // Retransmit, connect, accept, failure and copy are separate IDs and never counted.
        pid = 0;
        bytes = 0;
        upload = id is 10 or 26 or 42 or 58;
        if (!upload && id is not (11 or 27 or 43 or 59)) return NetworkEvent.Ignore;
        if (version != 0 || data.Length < 8) return NetworkEvent.Invalid;
        uint owner = BinaryPrimitives.ReadUInt32LittleEndian(data);
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(data[4..]);
        if (owner is <= 4 or > int.MaxValue || size == 0) return NetworkEvent.Ignore;
        pid = (int)owner;
        bytes = size;
        return NetworkEvent.Traffic;
    }

    internal sealed class EtwBatcher
    {
        private readonly object gate = new();
        private Dictionary<int, TrafficDelta> pending = [];
        private long cutoff;
        private bool invalid;
        private bool receivedData;

        internal void Add(int pid, uint bytes, bool upload, long eventTime)
        {
            lock (gate)
            {
                if (eventTime <= 0)
                {
                    invalid = true;
                    return;
                }
                if (invalid || eventTime <= cutoff) return;
                if (!pending.TryGetValue(pid, out var old))
                {
                    if (pending.Count >= MaxProcesses) { invalid = true; return; }
                    old = new(0, 0, eventTime, eventTime);
                }
                receivedData = true;
                pending[pid] = new(old.Up + (upload ? bytes : 0), old.Down + (upload ? 0 : bytes),
                    Math.Min(old.FirstEvent, eventTime), Math.Max(old.LastEvent, eventTime));
            }
        }

        internal void MarkInvalid()
        {
            lock (gate) invalid = true;
        }

        internal EtwBatch TakeBatch()
        {
            lock (gate)
            {
                var result = new EtwBatch(pending, invalid, receivedData);
                pending = [];
                return result;
            }
        }

        internal void Reset(long cutoffFileTime)
        {
            lock (gate)
            {
                pending.Clear();
                cutoff = cutoffFileTime;
                invalid = false;
                receivedData = false;
            }
        }
    }

    private sealed unsafe class EtwSession : IDisposable
    {
        private const uint Query = 0;
        private const uint Stop = 1;
        private const uint RealTime = 0x00000100;
        private const uint StopOnHybridShutdown = 0x00400000;
        private const uint IndependentSession = 0x08000000;
        private const uint TracedGuid = 0x00020000;
        private const uint ErrorNotFound = 4201; // ERROR_WMI_INSTANCE_NOT_FOUND
        private const int PropertiesPadding = 2048;
        private const ulong InvalidTrace = ulong.MaxValue;
        private readonly object controlGate = new();
        private readonly EtwBatcher batcher = new();
        private readonly Guid sessionId = Guid.NewGuid();
        private readonly string sessionName;
        private readonly EtwNative.EventCallback callback;
        private readonly Thread pump;
        private ulong controller;
        private ulong consumer = InvalidTrace;
        private TraceLoss lastLoss;
        private bool ended;
        private uint processResult;

        private EtwSession()
        {
            sessionName = "FolderLens-Network-" + sessionId.ToString("N");
            callback = OnEvent;
            pump = new Thread(Pump) { Name = "FolderLens network ETW", IsBackground = true };
        }

        internal static EtwSession? TryStart(out string issue, out bool permissionDenied)
        {
            var capture = new EtwSession();
            bool started = false;
            permissionDenied = false;
            try
            {
                uint status = capture.Start();
                started = status == 0;
                permissionDenied = status == 5; // ERROR_ACCESS_DENIED; never infer privilege from an issue string
                issue = started ? "" : Explain("启动", status);
                return started ? capture : null;
            }
            catch (Exception ex) when (ex is TypeLoadException or EntryPointNotFoundException or DllNotFoundException or BadImageFormatException or ThreadStateException)
            {
                issue = "Windows 网络 ETW 实时接口不可用。";
                return null;
            }
            finally
            {
                if (!started) capture.Dispose();
            }
        }

        private uint Start()
        {
            lock (controlGate)
            {
                byte* buffer = stackalloc byte[sizeof(EtwNative.Properties) + PropertiesPadding];
                var props = Prepare(buffer);
                props->Wnode.ClientContext = 1; // QPC; ProcessTrace normalizes to FILETIME.
                props->BufferSize = 32;        // KiB
                props->MinimumBuffers = 4;
                props->MaximumBuffers = (uint)Math.Clamp(Environment.ProcessorCount * 3, 24, 128);
                props->LogFileMode = RealTime | StopOnHybridShutdown | IndependentSession;
                props->FlushTimer = 1;
                uint result = EtwNative.StartTraceW(out ulong created, sessionName, props);
                if (result != 0) return result; // A name collision is never attached or stopped.
                controller = created;
                AppDomain.CurrentDomain.ProcessExit += ProcessExit;

                // Connect the real-time consumer before enabling any provider. No log file,
                // no AutoLogger or existing session, no user data payload/endpoint retention.
                var options = new EtwNative.OpenOptions { Event = Marshal.GetFunctionPointerForDelegate(callback) };
                consumer = EtwNative.OpenTraceFromRealTimeLogger(sessionName, &options, null);
                if (consumer is InvalidTrace or uint.MaxValue or 0)
                {
                    consumer = InvalidTrace;
                    uint error = (uint)Marshal.GetLastPInvokeError();
                    return error == 0 ? 13u : error;
                }
                pump.Start();

                ushort* filter = stackalloc ushort[2 + NetworkIds.Length];
                filter[0] = 1; // BOOLEAN FilterIn, reserved byte zero
                filter[1] = (ushort)NetworkIds.Length;
                NetworkIds.CopyTo(new Span<ushort>(filter + 2, NetworkIds.Length));
                var descriptor = new EtwNative.Filter {
                    Data = (ulong)(nuint)filter,
                    Length = (uint)((2 + NetworkIds.Length) * sizeof(ushort)),
                    Type = 0x80000200    // EVENT_FILTER_TYPE_EVENT_ID
                };
                var parameters = new EtwNative.EnableParameters {
                    Version = 2, Source = sessionId, Filter = &descriptor, FilterCount = 1
                };
                return EtwNative.EnableTraceEx2(controller, NetworkProvider, 1 /* ENABLE_PROVIDER */,
                    4 /* TRACE_LEVEL_INFORMATION */, 0x30 /* IPv4 | IPv6 */, 0, 1000, &parameters);
            }
        }

        private void OnEvent(EtwNative.EventRecord* record)
        {
            if (record == null || record->Header.ProviderId != NetworkProvider ||
                !NetworkIds.Contains(record->Header.Descriptor.Id))
                return;

            var payloadPrefix = record->UserData is not null && record->UserDataLength >= 8
                ? new ReadOnlySpan<byte>(record->UserData, 8) : [];
            var decoded = DecodeNetworkEvent(record->Header.Descriptor.Id, record->Header.Descriptor.Version,
                payloadPrefix, out int pid, out uint bytes, out bool upload);
            if (decoded == NetworkEvent.Invalid) batcher.MarkInvalid();
            else if (decoded == NetworkEvent.Traffic) batcher.Add(pid, bytes, upload, record->Header.Timestamp);
        }

        private void Pump()
        {
            // Stop/close outside the event/buffer callback; callback does not take controlGate.
            uint result = 13;
            try
            {
                ulong reader = consumer;
                if (reader != InvalidTrace) result = EtwNative.ProcessTrace(&reader, 1, 0, 0);
            }
            finally
            {
                lock (controlGate)
                {
                    ended = true;
                    processResult = result;
                    StopAndClose();
                }
            }
        }

        internal EtwBatch TakeBatch() => batcher.TakeBatch();
        internal void Reset(long cutoffFileTime) => batcher.Reset(cutoffFileTime);

        internal bool CheckHealth(out bool dropped, out string issue)
        {
            dropped = false;
            lock (controlGate)
            {
                if (ended || controller == 0)
                {
                    issue = Explain("采集已结束", processResult);
                    return false;
                }

                byte* buffer = stackalloc byte[sizeof(EtwNative.Properties) + PropertiesPadding];
                var properties = Prepare(buffer);
                uint status = EtwNative.ControlTraceW(0, sessionName, properties, Query);
                if (status != 0 || properties->Wnode.Guid != sessionId)
                {
                    issue = Explain("状态不可用", status == 0 ? ErrorNotFound : status);
                    return false;
                }
                var current = new TraceLoss(properties->EventsLost, properties->LogBuffersLost, properties->RealTimeBuffersLost);
                dropped = current != lastLoss;
                lastLoss = current;
                issue = "";
                return true;
            }
        }

        private EtwNative.Properties* Prepare(byte* buffer)
        {
            int capacity = checked(sizeof(EtwNative.Properties) + PropertiesPadding);
            new Span<byte>(buffer, capacity).Clear();
            var props = (EtwNative.Properties*)buffer;
            props->Wnode.BufferSize = (uint)capacity;
            props->Wnode.Guid = sessionId;
            props->Wnode.Flags = TracedGuid;
            props->LoggerNameOffset = (uint)sizeof(EtwNative.Properties);
            return props;
        }

        private void StopAndClose()
        {
            if (controller != 0)
            {
                byte* buffer = stackalloc byte[sizeof(EtwNative.Properties) + PropertiesPadding];
                // Only ever stop by our fresh session name; use the GUID as an independent
                // precondition, so a recycled native controller handle cannot touch another session.
                var properties = Prepare(buffer);
                uint status = EtwNative.ControlTraceW(0, sessionName, properties, Query);
                if (status == 0 && properties->Wnode.Guid == sessionId)
                {
                    // STOP disables providers. Keep the reader attached until after this call
                    // so Windows is not left queueing enabled provider data without a consumer.
                    status = EtwNative.ControlTraceW(0, sessionName, Prepare(buffer), Stop);
                    if (status == 234) status = 0; // ERROR_MORE_DATA; ETW already stopped.
                }
                if (status == 0 || status == ErrorNotFound) controller = 0;
            }
            if (consumer != InvalidTrace)
            {
                EtwNative.CloseTrace(consumer);
                consumer = InvalidTrace;
            }
            if (controller == 0) AppDomain.CurrentDomain.ProcessExit -= ProcessExit;
        }

        private void ProcessExit(object? sender, EventArgs args) => Dispose();

        public void Dispose()
        {
            lock (controlGate) StopAndClose();
            if (Thread.CurrentThread != pump && pump.IsAlive) pump.Join();
        }

        private static string Explain(string phase, uint status) => status == 5
            ? "当前账户权限不足，无法使用 Windows 网络 ETW。"
            : $"Windows 网络 ETW {phase}（Windows {status}）。";

        private readonly record struct TraceLoss(uint Events, uint FileBuffers, uint RealTimeBuffers);
    }

    private static unsafe class EtwNative
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct WnodeHeader
        {
            internal uint BufferSize, ProviderId;
            internal ulong HistoricalContext;
            internal long Timestamp;
            internal Guid Guid;
            internal uint ClientContext, Flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Properties
        {
            internal WnodeHeader Wnode;
            internal uint BufferSize, MinimumBuffers, MaximumBuffers, MaximumFileSize, LogFileMode, FlushTimer, EnableFlags;
            internal int AgeLimit;
            internal uint NumberOfBuffers, FreeBuffers, EventsLost, BuffersWritten, LogBuffersLost, RealTimeBuffersLost;
            internal nint LoggerThreadId;
            internal uint LogFileNameOffset, LoggerNameOffset;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct Filter
        {
            internal ulong Data;
            internal uint Length, Type;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EnableParameters
        {
            internal uint Version, EnableProperty, Flags;
            internal Guid Source;
            internal Filter* Filter;
            internal uint FilterCount;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct OpenOptions
        {
            internal uint Modes;
            internal nint Event, EventContext, Buffer, BufferContext;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EventDescriptor
        {
            internal ushort Id;
            internal byte Version, Channel, Level, Opcode;
            internal ushort Task;
            internal ulong Keyword;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EventHeader
        {
            internal ushort Size, HeaderType, Flags, Property;
            internal uint ThreadId, ProcessId;
            internal long Timestamp;
            internal Guid ProviderId;
            internal EventDescriptor Descriptor;
            internal ulong ProcessorTime;
            internal Guid ActivityId;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct EventRecord
        {
            internal EventHeader Header;
            internal uint BufferContext;
            internal ushort ExtendedDataCount, UserDataLength;
            internal nint ExtendedData;
            internal byte* UserData;
            internal nint UserContext;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        internal delegate void EventCallback(EventRecord* record);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern uint StartTraceW(out ulong handle, string name, Properties* properties);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        internal static extern uint ControlTraceW(ulong handle, string? name, Properties* properties, uint code);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        internal static extern uint EnableTraceEx2(ulong handle, in Guid provider, uint controlCode, byte level,
            ulong anyKeyword, ulong allKeywords, uint timeout, EnableParameters* parameters);

        [DllImport("sechost.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        internal static extern ulong OpenTraceFromRealTimeLogger(string name, OpenOptions* options, void* logFileHeader);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        internal static extern uint ProcessTrace(ulong* handles, uint count, nint startTime, nint endTime);

        [DllImport("advapi32.dll", ExactSpelling = true)]
        internal static extern uint CloseTrace(ulong handle);
    }
}
