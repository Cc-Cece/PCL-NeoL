using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace NeoLCore
{
    /// <summary>
    /// servers.dat（未压缩 NBT）读写：预置/更新森域长物服务器条目。
    /// 通用标签模型原样保留朋友的其他条目与未知字段（icon、acceptTextures 等）；
    /// 文件损坏或解析失败时绝不覆盖原文件，返回 false。
    /// </summary>
    public static class ServersDat
    {
        public const string FileName = "servers.dat";

        /// <summary>
        /// 拼服务器地址：端口为默认 25565（或无效）时只写主机名；
        /// 地址本身已带端口时原样使用。
        /// </summary>
        public static string BuildServerAddress(string address, int port)
        {
            var host = (address ?? string.Empty).Trim();
            if (host.Length == 0)
                return string.Empty;
            if (port <= 0 || port == 25565)
                return host;
            // 已带端口（单个冒号且冒号后为数字）则不重复拼；IPv6 地址含多个冒号，不在此处理
            var colon = host.LastIndexOf(':');
            if (colon > 0 && host.IndexOf(':') == colon &&
                int.TryParse(host.Substring(colon + 1), out _))
                return host;
            return host + ":" + port;
        }

        /// <summary>
        /// 确保 gameDir/servers.dat 中存在指定服务器条目：
        /// 按名称匹配已有条目并更新其地址（远端地址变更时自动跟随）；
        /// 名称未命中但地址相同则视为同一条目并更名，避免重复；
        /// 都未命中才在列表末尾新增。不动其他条目。
        /// </summary>
        /// <returns>成功写入（或已是最新无需写入）为 true；解析/写入失败为 false，原文件保持不变。</returns>
        public static bool EnsureServerEntry(string gameDir, string serverName, string address, int port)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(gameDir) ||
                    string.IsNullOrWhiteSpace(serverName) ||
                    string.IsNullOrWhiteSpace(address))
                    return false;

                var ip = BuildServerAddress(address, port);
                if (ip.Length == 0)
                    return false;

                Directory.CreateDirectory(gameDir);
                var path = Path.Combine(gameDir, FileName);

                CompoundTag root;
                if (File.Exists(path))
                {
                    var bytes = File.ReadAllBytes(path);
                    if (bytes.Length == 0)
                    {
                        root = new CompoundTag();
                    }
                    else
                    {
                        // 解析失败抛异常 -> 外层捕获返回 false，不覆盖原文件
                        root = NbtIo.ReadRoot(bytes);
                    }
                }
                else
                {
                    root = new CompoundTag();
                }

                var servers = root.GetOrCreateList("servers", NbtType.Compound);

                CompoundTag? byName = null;
                CompoundTag? byIp = null;
                foreach (var item in servers.Items)
                {
                    if (item is not CompoundTag entry)
                        continue;
                    var name = entry.GetString("name");
                    var entryIp = entry.GetString("ip");
                    if (byName == null && string.Equals(name, serverName, StringComparison.Ordinal))
                        byName = entry;
                    else if (byIp == null && string.Equals(entryIp, ip, StringComparison.OrdinalIgnoreCase))
                        byIp = entry;
                }

                var target = byName ?? byIp;
                bool changed;
                if (target == null)
                {
                    target = new CompoundTag();
                    target.SetString("name", serverName);
                    target.SetString("ip", ip);
                    servers.Items.Add(target);
                    changed = true;
                }
                else
                {
                    changed = !string.Equals(target.GetString("name"), serverName, StringComparison.Ordinal) ||
                              !string.Equals(target.GetString("ip"), ip, StringComparison.Ordinal);
                    if (changed)
                    {
                        target.SetString("name", serverName);
                        target.SetString("ip", ip);
                    }
                }

                if (!changed && File.Exists(path))
                    return true;

                var data = NbtIo.WriteRoot(root);
                var tempPath = path + ".neoltmp";
                File.WriteAllBytes(tempPath, data);
                if (File.Exists(path))
                    File.Delete(path);
                File.Move(tempPath, path);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    internal enum NbtType : byte
    {
        End = 0,
        Byte = 1,
        Short = 2,
        Int = 3,
        Long = 4,
        Float = 5,
        Double = 6,
        ByteArray = 7,
        String = 8,
        List = 9,
        Compound = 10,
        IntArray = 11,
        LongArray = 12
    }

    internal abstract class NbtTag
    {
        public abstract NbtType Type { get; }
    }

    internal sealed class PrimitiveTag : NbtTag
    {
        public PrimitiveTag(NbtType type, object value)
        {
            Type = type;
            Value = value;
        }

        public override NbtType Type { get; }
        public object Value { get; }
    }

    internal sealed class StringTag : NbtTag
    {
        public StringTag(string value) => Value = value ?? string.Empty;
        public override NbtType Type => NbtType.String;
        public string Value { get; set; }
    }

    internal sealed class ListTag : NbtTag
    {
        public ListTag(NbtType elementType)
        {
            ElementType = elementType;
        }

        public override NbtType Type => NbtType.List;
        public NbtType ElementType { get; set; }
        public List<NbtTag> Items { get; } = new List<NbtTag>();
    }

    internal sealed class CompoundTag : NbtTag
    {
        // 保持原有字段顺序，新增字段追加到末尾
        public List<KeyValuePair<string, NbtTag>> Entries { get; } = new List<KeyValuePair<string, NbtTag>>();

        public override NbtType Type => NbtType.Compound;

        public NbtTag? Get(string name)
        {
            foreach (var entry in Entries)
            {
                if (entry.Key == name)
                    return entry.Value;
            }
            return null;
        }

        public void Set(string name, NbtTag tag)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].Key == name)
                {
                    Entries[i] = new KeyValuePair<string, NbtTag>(name, tag);
                    return;
                }
            }
            Entries.Add(new KeyValuePair<string, NbtTag>(name, tag));
        }

        public string GetString(string name)
        {
            return (Get(name) as StringTag)?.Value ?? string.Empty;
        }

        public void SetString(string name, string value)
        {
            if (Get(name) is StringTag existing)
                existing.Value = value;
            else
                Set(name, new StringTag(value));
        }

        public ListTag GetOrCreateList(string name, NbtType elementType)
        {
            if (Get(name) is ListTag existing)
            {
                if (existing.ElementType == NbtType.End && existing.Items.Count == 0)
                    existing.ElementType = elementType;
                return existing;
            }
            var list = new ListTag(elementType);
            Set(name, list);
            return list;
        }
    }

    /// <summary>
    /// NBT 大端读写，字符串为 Java 修改版 UTF-8（DataOutput.writeUTF 格式）。
    /// </summary>
    internal static class NbtIo
    {
        private const int MaxDepth = 128;
        private const int MaxElements = 1_000_000;

        public static CompoundTag ReadRoot(byte[] data)
        {
            using var stream = new MemoryStream(data, writable: false);
            var type = (NbtType)ReadByte(stream);
            if (type != NbtType.Compound)
                throw new InvalidDataException("servers.dat 根标签不是 Compound");
            ReadUtf(stream); // 根标签名（通常为空串）
            return ReadCompound(stream, 0);
        }

        public static byte[] WriteRoot(CompoundTag root)
        {
            using var stream = new MemoryStream();
            stream.WriteByte((byte)NbtType.Compound);
            WriteUtf(stream, string.Empty);
            WriteCompound(stream, root);
            return stream.ToArray();
        }

        private static NbtTag ReadPayload(Stream stream, NbtType type, int depth)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException("NBT 嵌套过深");
            switch (type)
            {
                case NbtType.Byte:
                    return new PrimitiveTag(type, (sbyte)ReadByte(stream));
                case NbtType.Short:
                    return new PrimitiveTag(type, ReadInt16(stream));
                case NbtType.Int:
                    return new PrimitiveTag(type, ReadInt32(stream));
                case NbtType.Long:
                    return new PrimitiveTag(type, ReadInt64(stream));
                case NbtType.Float:
                    return new PrimitiveTag(type, BitConverter.ToSingle(BitConverter.GetBytes(ReadInt32(stream)), 0));
                case NbtType.Double:
                    return new PrimitiveTag(type, BitConverter.ToDouble(BitConverter.GetBytes(ReadInt64(stream)), 0));
                case NbtType.ByteArray:
                {
                    var length = ReadLength(stream);
                    var bytes = ReadExact(stream, length);
                    return new PrimitiveTag(type, bytes);
                }
                case NbtType.String:
                    return new StringTag(ReadUtf(stream));
                case NbtType.List:
                {
                    var elementType = (NbtType)ReadByte(stream);
                    var length = ReadLength(stream);
                    if (length > 0 && elementType == NbtType.End)
                        throw new InvalidDataException("NBT List 元素类型为 End 但长度非零");
                    var list = new ListTag(elementType);
                    for (int i = 0; i < length; i++)
                        list.Items.Add(ReadPayload(stream, elementType, depth + 1));
                    return list;
                }
                case NbtType.Compound:
                    return ReadCompound(stream, depth + 1);
                case NbtType.IntArray:
                {
                    var length = ReadLength(stream);
                    var values = new int[length];
                    for (int i = 0; i < length; i++)
                        values[i] = ReadInt32(stream);
                    return new PrimitiveTag(type, values);
                }
                case NbtType.LongArray:
                {
                    var length = ReadLength(stream);
                    var values = new long[length];
                    for (int i = 0; i < length; i++)
                        values[i] = ReadInt64(stream);
                    return new PrimitiveTag(type, values);
                }
                default:
                    throw new InvalidDataException($"未知 NBT 标签类型 {(byte)type}");
            }
        }

        private static CompoundTag ReadCompound(Stream stream, int depth)
        {
            if (depth > MaxDepth)
                throw new InvalidDataException("NBT 嵌套过深");
            var compound = new CompoundTag();
            while (true)
            {
                var type = (NbtType)ReadByte(stream);
                if (type == NbtType.End)
                    return compound;
                var name = ReadUtf(stream);
                var tag = ReadPayload(stream, type, depth);
                // 同名字段保留首个位置、以后者为准，避免重复键
                compound.Set(name, tag);
                if (compound.Entries.Count > MaxElements)
                    throw new InvalidDataException("NBT Compound 字段过多");
            }
        }

        private static void WritePayload(Stream stream, NbtTag tag)
        {
            switch (tag)
            {
                case StringTag stringTag:
                    WriteUtf(stream, stringTag.Value);
                    break;
                case ListTag listTag:
                    stream.WriteByte((byte)listTag.ElementType);
                    WriteInt32(stream, listTag.Items.Count);
                    foreach (var item in listTag.Items)
                        WritePayload(stream, item);
                    break;
                case CompoundTag compoundTag:
                    WriteCompound(stream, compoundTag);
                    break;
                case PrimitiveTag primitive:
                    WritePrimitive(stream, primitive);
                    break;
                default:
                    throw new InvalidDataException("未知 NBT 标签对象");
            }
        }

        private static void WriteCompound(Stream stream, CompoundTag compound)
        {
            foreach (var entry in compound.Entries)
            {
                stream.WriteByte((byte)entry.Value.Type);
                WriteUtf(stream, entry.Key);
                WritePayload(stream, entry.Value);
            }
            stream.WriteByte((byte)NbtType.End);
        }

        private static void WritePrimitive(Stream stream, PrimitiveTag tag)
        {
            switch (tag.Type)
            {
                case NbtType.Byte:
                    stream.WriteByte((byte)(sbyte)tag.Value);
                    break;
                case NbtType.Short:
                    WriteInt16(stream, (short)tag.Value);
                    break;
                case NbtType.Int:
                    WriteInt32(stream, (int)tag.Value);
                    break;
                case NbtType.Long:
                    WriteInt64(stream, (long)tag.Value);
                    break;
                case NbtType.Float:
                    WriteInt32(stream, BitConverter.ToInt32(BitConverter.GetBytes((float)tag.Value), 0));
                    break;
                case NbtType.Double:
                    WriteInt64(stream, BitConverter.ToInt64(BitConverter.GetBytes((double)tag.Value), 0));
                    break;
                case NbtType.ByteArray:
                {
                    var bytes = (byte[])tag.Value;
                    WriteInt32(stream, bytes.Length);
                    stream.Write(bytes, 0, bytes.Length);
                    break;
                }
                case NbtType.IntArray:
                {
                    var values = (int[])tag.Value;
                    WriteInt32(stream, values.Length);
                    foreach (var value in values)
                        WriteInt32(stream, value);
                    break;
                }
                case NbtType.LongArray:
                {
                    var values = (long[])tag.Value;
                    WriteInt32(stream, values.Length);
                    foreach (var value in values)
                        WriteInt64(stream, value);
                    break;
                }
                default:
                    throw new InvalidDataException($"未知 NBT 基础标签类型 {(byte)tag.Type}");
            }
        }

        private static byte ReadByte(Stream stream)
        {
            int value = stream.ReadByte();
            if (value < 0)
                throw new EndOfStreamException("NBT 数据意外结束");
            return (byte)value;
        }

        private static byte[] ReadExact(Stream stream, int length)
        {
            var buffer = new byte[length];
            int offset = 0;
            while (offset < length)
            {
                int read = stream.Read(buffer, offset, length - offset);
                if (read <= 0)
                    throw new EndOfStreamException("NBT 数据意外结束");
                offset += read;
            }
            return buffer;
        }

        private static short ReadInt16(Stream stream)
        {
            var b = ReadExact(stream, 2);
            return (short)((b[0] << 8) | b[1]);
        }

        private static int ReadInt32(Stream stream)
        {
            var b = ReadExact(stream, 4);
            return (b[0] << 24) | (b[1] << 16) | (b[2] << 8) | b[3];
        }

        private static long ReadInt64(Stream stream)
        {
            var b = ReadExact(stream, 8);
            long value = 0;
            foreach (var octet in b)
                value = (value << 8) | octet;
            return value;
        }

        private static int ReadLength(Stream stream)
        {
            var length = ReadInt32(stream);
            if (length < 0 || length > MaxElements)
                throw new InvalidDataException("NBT 长度字段无效");
            return length;
        }

        private static void WriteInt16(Stream stream, short value)
        {
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteInt32(Stream stream, int value)
        {
            stream.WriteByte((byte)(value >> 24));
            stream.WriteByte((byte)(value >> 16));
            stream.WriteByte((byte)(value >> 8));
            stream.WriteByte((byte)value);
        }

        private static void WriteInt64(Stream stream, long value)
        {
            for (int shift = 56; shift >= 0; shift -= 8)
                stream.WriteByte((byte)(value >> shift));
        }

        /// <summary>Java 修改版 UTF-8：按 UTF-16 代码单元编码，NUL 用两字节形式。</summary>
        private static string ReadUtf(Stream stream)
        {
            int length = (ReadByte(stream) << 8) | ReadByte(stream);
            var bytes = ReadExact(stream, length);
            var builder = new StringBuilder(length);
            int i = 0;
            while (i < bytes.Length)
            {
                byte first = bytes[i++];
                if (first < 0x80)
                {
                    builder.Append((char)first);
                }
                else if ((first & 0xE0) == 0xC0)
                {
                    if (i >= bytes.Length)
                        throw new InvalidDataException("NBT 字符串编码损坏");
                    byte second = bytes[i++];
                    if ((second & 0xC0) != 0x80)
                        throw new InvalidDataException("NBT 字符串编码损坏");
                    builder.Append((char)(((first & 0x1F) << 6) | (second & 0x3F)));
                }
                else if ((first & 0xF0) == 0xE0)
                {
                    if (i + 1 >= bytes.Length)
                        throw new InvalidDataException("NBT 字符串编码损坏");
                    byte second = bytes[i++];
                    byte third = bytes[i++];
                    if ((second & 0xC0) != 0x80 || (third & 0xC0) != 0x80)
                        throw new InvalidDataException("NBT 字符串编码损坏");
                    builder.Append((char)(((first & 0x0F) << 12) | ((second & 0x3F) << 6) | (third & 0x3F)));
                }
                else
                {
                    throw new InvalidDataException("NBT 字符串编码损坏");
                }
            }
            return builder.ToString();
        }

        private static void WriteUtf(Stream stream, string value)
        {
            value ??= string.Empty;
            using var buffer = new MemoryStream();
            foreach (char c in value)
            {
                if (c >= 0x0001 && c <= 0x007F)
                {
                    buffer.WriteByte((byte)c);
                }
                else if (c <= 0x07FF)
                {
                    buffer.WriteByte((byte)(0xC0 | (c >> 6)));
                    buffer.WriteByte((byte)(0x80 | (c & 0x3F)));
                }
                else
                {
                    buffer.WriteByte((byte)(0xE0 | (c >> 12)));
                    buffer.WriteByte((byte)(0x80 | ((c >> 6) & 0x3F)));
                    buffer.WriteByte((byte)(0x80 | (c & 0x3F)));
                }
            }
            var bytes = buffer.ToArray();
            if (bytes.Length > 0xFFFF)
                throw new InvalidDataException("NBT 字符串过长");
            stream.WriteByte((byte)(bytes.Length >> 8));
            stream.WriteByte((byte)bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }
    }
}
