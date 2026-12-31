using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using STATSTG = System.Runtime.InteropServices.ComTypes.STATSTG;
using System.Threading;

namespace MyMouseShare
{
    internal sealed class OfferedFile
    {
        internal string Name, Path;
        internal long Length, Modified;
    }

    internal sealed class FileOffer
    {
        internal Guid Id;
        internal OfferedFile[] Files;
        internal const int MaxFiles = 128;
        internal const int MaxMetadata = 128 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);

        internal static FileOffer FromPaths(IEnumerable<string> paths)
        {
            var files = new List<OfferedFile>();
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in paths)
            {
                if (files.Count >= MaxFiles) return null;
                var info = new FileInfo(path);
                if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
                    !ValidName(info.Name) || !names.Add(info.Name)) return null;
                files.Add(new OfferedFile { Name = info.Name, Path = info.FullName, Length = info.Length,
                    Modified = info.LastWriteTimeUtc.ToFileTimeUtc() });
            }
            return files.Count == 0 ? null : new FileOffer { Id = Guid.NewGuid(), Files = files.ToArray() };
        }

        private static bool ValidName(string name)
        {
            if (String.IsNullOrEmpty(name) || name.Length > 255 || name.EndsWith(".") || name.EndsWith(" ") ||
                name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name.IndexOfAny(new[] { '/', '\\', ':' }) >= 0) return false;
            string stem = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            return stem != "CON" && stem != "PRN" && stem != "AUX" && stem != "NUL" &&
                stem != "CONIN$" && stem != "CONOUT$" &&
                !(stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) &&
                  "123456789¹²³".IndexOf(stem[3]) >= 0);
        }

        internal byte[] Encode()
        {
            using (var memory = new MemoryStream())
            using (var writer = new BinaryWriter(memory, Utf8))
            {
                writer.Write(Id.ToByteArray());
                writer.Write(Files.Length);
                foreach (OfferedFile file in Files)
                {
                    byte[] name = Utf8.GetBytes(file.Name);
                    writer.Write(name.Length);
                    writer.Write(name);
                    writer.Write(file.Length);
                    writer.Write(file.Modified);
                }
                return memory.ToArray();
            }
        }

        internal static FileOffer Decode(byte[] payload)
        {
            using (var memory = new MemoryStream(payload, false))
            using (var reader = new BinaryReader(memory, Utf8))
            {
                var id = new Guid(reader.ReadBytes(16));
                int count = reader.ReadInt32();
                if (count < 1 || count > MaxFiles) throw new InvalidDataException("Invalid file count.");
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var files = new OfferedFile[count];
                for (int i = 0; i < count; i++)
                {
                    int bytes = reader.ReadInt32();
                    if (bytes < 1 || bytes > 1020) throw new InvalidDataException("Invalid filename length.");
                    byte[] nameBytes = reader.ReadBytes(bytes);
                    if (nameBytes.Length != bytes) throw new EndOfStreamException();
                    string name = Utf8.GetString(nameBytes);
                    long size = reader.ReadInt64(), modified = reader.ReadInt64();
                    if (!ValidName(name) || !names.Add(name) || size < 0 || modified < 0 ||
                        modified > DateTime.MaxValue.ToFileTimeUtc()) throw new InvalidDataException("Invalid file descriptor.");
                    files[i] = new OfferedFile { Name = name, Length = size, Modified = modified };
                }
                if (memory.Position != memory.Length) throw new InvalidDataException("Unexpected file descriptor data.");
                return new FileOffer { Id = id, Files = files };
            }
        }
    }

    internal sealed class FileExchange
    {
        internal const int Chunk = 128 * 1024;
        private readonly Connection link;
        private readonly ConcurrentDictionary<int, ReadReply> replies = new ConcurrentDictionary<int, ReadReply>();
        private readonly object offersLock = new object();
        private readonly SemaphoreSlim readSlots = new SemaphoreSlim(2);
        private FileOffer offered;
        private readonly Dictionary<Guid, FileOffer> dragOffers = new Dictionary<Guid, FileOffer>();
        private readonly Queue<Guid> dragOrder = new Queue<Guid>();
        private readonly HashSet<Guid> readyDrags = new HashSet<Guid>();
        private int nextRequest;

        private sealed class ReadReply
        {
            internal readonly object Gate = new object();
            internal bool Done;
            internal int Error;
            internal byte[] Bytes;
        }

        internal FileExchange(Connection connection) { link = connection; }

        internal bool Offer(FileOffer offer)
        {
            lock (offersLock)
            {
                if (!link.Send(new Packet(Packet.FileOffer, offer.Encode()))) return false;
                offered = offer;
                return true;
            }
        }

        internal bool OfferDrag(FileOffer offer)
        {
            lock (offersLock)
            {
                if (!link.Send(new Packet(Packet.DragOffer, offer.Encode()))) return false;
                if (dragOrder.Count == 16)
                {
                    Guid expired = dragOrder.Dequeue();
                    dragOffers.Remove(expired);
                    readyDrags.Remove(expired);
                }
                dragOrder.Enqueue(offer.Id);
                dragOffers.Add(offer.Id, offer);
                return true;
            }
        }

        internal void ApproveDrag(Guid id)
        {
            lock (offersLock)
            {
                if (dragOffers.ContainsKey(id)) readyDrags.Add(id);
            }
        }

        internal void ClearOffer() { lock (offersLock) offered = null; }

        internal byte[] Read(FileOffer offer, int index, long offset, int count)
        {
            int request = Interlocked.Increment(ref nextRequest);
            var reply = new ReadReply();
            if (!replies.TryAdd(request, reply)) throw new IOException("Too many open file requests.");
            try
            {
                byte[] command = new byte[28];
                Buffer.BlockCopy(offer.Id.ToByteArray(), 0, command, 0, 16);
                Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, command, 16, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(count), 0, command, 24, 4);
                if (!link.Send(new Packet(Packet.FileRead, command, request, index)))
                    throw new IOException("The file transfer connection closed.");
                var clock = System.Diagnostics.Stopwatch.StartNew();
                lock (reply.Gate)
                {
                    while (!reply.Done && link.Alive && clock.ElapsedMilliseconds < 12000)
                        Monitor.Wait(reply.Gate, 150);
                    if (!reply.Done || reply.Error != 0 || reply.Bytes.Length != count)
                        throw new IOException("The source file changed, was removed, or could not be read.");
                    return reply.Bytes;
                }
            }
            finally { replies.TryRemove(request, out reply); }
        }

        internal bool Handle(Packet packet)
        {
            if (packet.Kind == Packet.FileData)
            {
                ReadReply reply;
                if (replies.TryGetValue(packet.B, out reply))
                {
                    lock (reply.Gate)
                    {
                        if (!reply.Done)
                        {
                            reply.Bytes = packet.Payload;
                            reply.Error = packet.C;
                            reply.Done = true;
                            Monitor.PulseAll(reply.Gate);
                        }
                    }
                }
                return true;
            }
            if (packet.Kind != Packet.FileRead) return false;
            if (!readSlots.Wait(0))
            {
                link.Send(new Packet(Packet.FileData, new byte[0], packet.B, 1));
                return true;
            }
            ThreadPool.QueueUserWorkItem(delegate
            {
                try { SendFileData(packet); }
                finally { readSlots.Release(); }
            });
            return true;
        }

        private void SendFileData(Packet packet)
        {
            try
            {
                var id = new Guid(packet.Payload.Take(16).ToArray());
                long offset = BitConverter.ToInt64(packet.Payload, 16);
                int count = BitConverter.ToInt32(packet.Payload, 24);
                OfferedFile file;
                lock (offersLock)
                {
                    FileOffer selection = offered;
                    if (selection == null || selection.Id != id)
                    {
                        if (!readyDrags.Contains(id) || !dragOffers.TryGetValue(id, out selection))
                            throw new IOException();
                    }
                    if (packet.C < 0 || packet.C >= selection.Files.Length) throw new IOException();
                    file = selection.Files[packet.C];
                }
                if (offset < 0 || count < 1 || count > Chunk || offset > file.Length || count > file.Length - offset)
                    throw new IOException();
                byte[] data = new byte[count];
                using (var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    if ((File.GetAttributes(file.Path) & FileAttributes.ReparsePoint) != 0 ||
                        stream.Length != file.Length || File.GetLastWriteTimeUtc(file.Path).ToFileTimeUtc() != file.Modified)
                        throw new IOException();
                    stream.Position = offset;
                    int filled = 0;
                    while (filled < count)
                    {
                        int read = stream.Read(data, filled, count - filled);
                        if (read == 0) throw new EndOfStreamException();
                        filled += read;
                    }
                }
                link.Send(new Packet(Packet.FileData, data, packet.B));
            }
            catch (Exception)
            {
                link.Send(new Packet(Packet.FileData, new byte[0], packet.B, 1));
            }
        }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class ExplorerFiles : System.Runtime.InteropServices.ComTypes.IDataObject
    {
        private const int FormatError = unchecked((int)0x80040064);
        private const int IndexError = unchecked((int)0x80040068);
        private const int MediumError = unchecked((int)0x80040069);
        private readonly FileOffer offer;
        private readonly FileExchange exchange;
        private readonly short descriptor = Format("FileGroupDescriptorW");
        private readonly short contents = Format("FileContents");
        private readonly short dropEffect = Format("Preferred DropEffect");

        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr handle);
        [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

        internal ExplorerFiles(FileOffer files, FileExchange source) { offer = files; exchange = source; }
        private static short Format(string name) { return unchecked((short)RegisterClipboardFormat(name)); }

        public int QueryGetData(ref FORMATETC format)
        {
            if (format.dwAspect != DVASPECT.DVASPECT_CONTENT) return FormatError;
            if (format.cfFormat == contents)
            {
                if (format.lindex < 0 || format.lindex >= offer.Files.Length) return IndexError;
                return (format.tymed & TYMED.TYMED_ISTREAM) != 0 ? 0 : MediumError;
            }
            if (format.cfFormat != descriptor && format.cfFormat != dropEffect) return FormatError;
            return (format.tymed & TYMED.TYMED_HGLOBAL) != 0 ? 0 : MediumError;
        }

        public void GetData(ref FORMATETC format, out STGMEDIUM medium)
        {
            int response = QueryGetData(ref format);
            if (response != 0) Marshal.ThrowExceptionForHR(response);
            if (format.cfFormat == contents)
            {
                var stream = new RemoteFileStream(exchange, offer, format.lindex);
                medium = new STGMEDIUM { tymed = TYMED.TYMED_ISTREAM,
                    unionmember = Marshal.GetComInterfaceForObject(stream, typeof(IStream)) };
                return;
            }
            byte[] bytes = format.cfFormat == descriptor ? Descriptors() : BitConverter.GetBytes(1);
            IntPtr handle = GlobalAlloc(0x0002, new UIntPtr((uint)bytes.Length));
            if (handle == IntPtr.Zero) throw new OutOfMemoryException();
            IntPtr pointer = GlobalLock(handle);
            if (pointer == IntPtr.Zero)
            {
                GlobalFree(handle);
                throw new OutOfMemoryException();
            }
            try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
            finally { GlobalUnlock(handle); }
            medium = new STGMEDIUM { tymed = TYMED.TYMED_HGLOBAL, unionmember = handle };
        }

        private byte[] Descriptors()
        {
            const int length = 592;
            var data = new byte[4 + length * offer.Files.Length];
            Buffer.BlockCopy(BitConverter.GetBytes(offer.Files.Length), 0, data, 0, 4);
            for (int index = 0; index < offer.Files.Length; index++)
            {
                OfferedFile file = offer.Files[index];
                int start = 4 + index * length;
                Buffer.BlockCopy(BitConverter.GetBytes(0x80004064u), 0, data, start, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(0x80), 0, data, start + 36, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(file.Modified), 0, data, start + 56, 8);
                Buffer.BlockCopy(BitConverter.GetBytes((uint)(file.Length >> 32)), 0, data, start + 64, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(unchecked((uint)file.Length)), 0, data, start + 68, 4);
                byte[] name = Encoding.Unicode.GetBytes(file.Name);
                Buffer.BlockCopy(name, 0, data, start + 72, name.Length);
            }
            return data;
        }

        public IEnumFORMATETC EnumFormatEtc(DATADIR direction)
        {
            if (direction != DATADIR.DATADIR_GET) throw new COMException(null, unchecked((int)0x80004001));
            return new FileFormats(new[] { Entry(descriptor, TYMED.TYMED_HGLOBAL, -1),
                Entry(contents, TYMED.TYMED_ISTREAM, 0), Entry(dropEffect, TYMED.TYMED_HGLOBAL, -1) });
        }

        private static FORMATETC Entry(short id, TYMED medium, int index)
        {
            return new FORMATETC { cfFormat = id, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = index, tymed = medium };
        }

        public void GetDataHere(ref FORMATETC format, ref STGMEDIUM medium) { Marshal.ThrowExceptionForHR(MediumError); }
        public int GetCanonicalFormatEtc(ref FORMATETC format, out FORMATETC updated)
        { updated = format; updated.ptd = IntPtr.Zero; return 0x00040130; }
        public void SetData(ref FORMATETC format, ref STGMEDIUM medium, bool release)
        { if (release) ReleaseStgMedium(ref medium); }
        public int DAdvise(ref FORMATETC format, ADVF flags, IAdviseSink sink, out int connection)
        { connection = 0; return unchecked((int)0x80040003); }
        public void DUnadvise(int connection) { Marshal.ThrowExceptionForHR(unchecked((int)0x80040003)); }
        public int EnumDAdvise(out IEnumSTATDATA enumerator)
        { enumerator = null; return unchecked((int)0x80040003); }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class FileFormats : IEnumFORMATETC
    {
        private readonly FORMATETC[] formats;
        private int position;
        internal FileFormats(FORMATETC[] formats, int index = 0) { this.formats = formats; position = index; }
        public int Next(int count, FORMATETC[] output, int[] fetched)
        {
            int copied = 0;
            while (copied < count && position < formats.Length) output[copied++] = formats[position++];
            if (fetched != null && fetched.Length != 0) fetched[0] = copied;
            return copied == count ? 0 : 1;
        }
        public int Skip(int count)
        {
            int step = Math.Min(count, formats.Length - position);
            position += step;
            return step == count ? 0 : 1;
        }
        public int Reset() { position = 0; return 0; }
        public void Clone(out IEnumFORMATETC clone) { clone = new FileFormats(formats, position); }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    public sealed class RemoteFileStream : IStream
    {
        private readonly FileExchange exchange;
        private readonly FileOffer offer;
        private readonly int index;
        private long position;

        internal RemoteFileStream(FileExchange exchange, FileOffer offer, int index, long position = 0)
        { this.exchange = exchange; this.offer = offer; this.index = index; this.position = position; }

        public void Read(byte[] buffer, int count, IntPtr bytesRead)
        {
            if (bytesRead != IntPtr.Zero) Marshal.WriteInt32(bytesRead, 0);
            int target = (int)Math.Min(count, Math.Max(0, offer.Files[index].Length - position));
            int copied = 0;
            try
            {
                while (copied < target)
                {
                    int chunk = Math.Min(FileExchange.Chunk, target - copied);
                    byte[] part = exchange.Read(offer, index, position, chunk);
                    Buffer.BlockCopy(part, 0, buffer, copied, part.Length);
                    copied += part.Length;
                    position += part.Length;
                }
            }
            catch (IOException error) { throw new COMException(error.Message, unchecked((int)0x8003001E)); }
            if (bytesRead != IntPtr.Zero) Marshal.WriteInt32(bytesRead, copied);
        }

        public void Seek(long move, int origin, IntPtr newPosition)
        {
            if (origin < 0 || origin > 2) Marshal.ThrowExceptionForHR(unchecked((int)0x80030001));
            long start = origin == 0 ? 0 : origin == 1 ? position : offer.Files[index].Length;
            long next = checked(start + move);
            if (next < 0) Marshal.ThrowExceptionForHR(unchecked((int)0x80030019));
            position = next;
            if (newPosition != IntPtr.Zero) Marshal.WriteInt64(newPosition, position);
        }

        public void CopyTo(IStream destination, long count, IntPtr read, IntPtr written)
        {
            var buffer = new byte[FileExchange.Chunk];
            long total = 0;
            IntPtr completed = Marshal.AllocCoTaskMem(4);
            try
            {
                while (total < count)
                {
                    Read(buffer, (int)Math.Min(buffer.Length, count - total), completed);
                    int copied = Marshal.ReadInt32(completed);
                    if (copied == 0) break;
                    Marshal.WriteInt32(completed, 0);
                    destination.Write(buffer, copied, completed);
                    int accepted = Marshal.ReadInt32(completed);
                    total += accepted;
                    if (accepted != copied) Marshal.ThrowExceptionForHR(unchecked((int)0x8003001D));
                }
            }
            finally
            {
                if (read != IntPtr.Zero) Marshal.WriteInt64(read, total);
                if (written != IntPtr.Zero) Marshal.WriteInt64(written, total);
                Marshal.FreeCoTaskMem(completed);
            }
        }

        public void Stat(out STATSTG status, int flags)
        {
            status = new STATSTG { type = 2, cbSize = offer.Files[index].Length,
                pwcsName = (flags & 1) == 0 ? offer.Files[index].Name : null };
        }

        public void Clone(out IStream copy) { copy = new RemoteFileStream(exchange, offer, index, position); }
        public void Write(byte[] buffer, int count, IntPtr written) { Marshal.ThrowExceptionForHR(unchecked((int)0x80030005)); }
        public void SetSize(long size) { Marshal.ThrowExceptionForHR(unchecked((int)0x80030005)); }
        public void Commit(int flags) { }
        public void Revert() { Marshal.ThrowExceptionForHR(unchecked((int)0x80030001)); }
        public void LockRegion(long offset, long count, int type) { Marshal.ThrowExceptionForHR(unchecked((int)0x80030001)); }
        public void UnlockRegion(long offset, long count, int type) { Marshal.ThrowExceptionForHR(unchecked((int)0x80030001)); }
    }
}
