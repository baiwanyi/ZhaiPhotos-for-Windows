/**
 * 媒体内容指纹计算器。
 * 职责：对单个媒体文件做流式全文件 SHA-256，产出收藏跨目录关联使用的内容指纹。
 * 复用约定：唯一算法入口同时供扫描写入与存量后台回填调用，保证两处指纹口径一致；
 *          指纹为小写十六进制字符串，不包含路径与文件名，读取失败返回 null。
 * 关键约束：文件可能被杀软或播放器占用，必须使用共享读打开；大文件流式分块读取，禁止整文件载入内存；
 *          异常一律吞掉返回 null，由调用方按「暂缺指纹」处理，不得中断扫描或回填。
 */

using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;

namespace ZhaiPhotos.Core.Services;

/// <summary>媒体内容指纹计算器。</summary>
public static class MediaContentHasher
{
    private const int BufferSize = 1024 * 1024;

    /// <summary>快速采样指纹的单段长度（头/中/尾各读取 64KB）。</summary>
    private const int SampleSize = 64 * 1024;

    /// <summary>文件读取缓冲：流式顺序读，避免为每个文件申请大块托管缓冲。</summary>
    private const int FileBufferSize = 64 * 1024;

    /// <summary>计算文件的 SHA-256 内容指纹。</summary>
    /// <param name="path">文件完整路径。</param>
    /// <returns>小写十六进制指纹；文件不存在或读取失败时为 null。</returns>
    public static string? TryComputeHash(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileBufferSize,
                FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            // 复用共享缓冲区：扫描/回填会对整库逐文件计算，逐文件分配 1 MB 会制造巨额短命大对象压力。
            var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);

            try
            {
                int read;
                while ((read = stream.Read(buffer, 0, BufferSize)) > 0)
                {
                    hash.AppendData(buffer, 0, read);
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>计算文件的快速采样指纹：文件大小 + 头/中/尾各最多 64KB 的 SHA-256。</summary>
    /// <param name="path">文件完整路径。</param>
    /// <returns>小写十六进制采样指纹；文件不存在或读取失败时为 null。</returns>
    /// <remarks>
    /// 采样指纹只用于索引阶段的收藏候选预筛，碰撞风险由收藏时/候选命中后的全量 SHA-256 确认兜底；
    /// 文件不存在或大小不足时按实际可读区间采样，规则确定即可保持跨进程一致。
    /// </remarks>
    public static string? TryComputeQuickHash(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                FileBufferSize,
                FileOptions.SequentialScan);
            var length = stream.Length;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

            Span<byte> lengthBytes = stackalloc byte[sizeof(long)];
            BinaryPrimitives.WriteInt64LittleEndian(lengthBytes, length);
            hash.AppendData(lengthBytes);

            var buffer = ArrayPool<byte>.Shared.Rent(SampleSize);

            try
            {
                var headLength = (int)Math.Min(SampleSize, length);
                AppendSegment(stream, hash, buffer, 0, headLength);

                if (length > SampleSize)
                {
                    var middleStart = Math.Max(0, (length / 2) - (SampleSize / 2));
                    middleStart = Math.Min(middleStart, length - SampleSize);
                    AppendSegment(stream, hash, buffer, middleStart, SampleSize);

                    var tailLength = (int)Math.Min(SampleSize, length);
                    AppendSegment(stream, hash, buffer, length - tailLength, tailLength);
                }

                return Convert.ToHexStringLower(hash.GetHashAndReset());
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>从指定偏移读取一段字节追加到哈希；读取不足（文件被截断）时按实际读取量结束。</summary>
    private static void AppendSegment(
        FileStream stream,
        IncrementalHash hash,
        byte[] buffer,
        long offset,
        int count)
    {
        if (count <= 0)
        {
            return;
        }

        stream.Seek(offset, SeekOrigin.Begin);
        var remaining = count;

        while (remaining > 0)
        {
            var read = stream.Read(buffer, 0, Math.Min(buffer.Length, remaining));

            if (read <= 0)
            {
                return;
            }

            hash.AppendData(buffer, 0, read);
            remaining -= read;
        }
    }
}
