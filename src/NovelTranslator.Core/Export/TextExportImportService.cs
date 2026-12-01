using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Export;

public class TextExportImportService
{
    private const long MaxTxtImportBytes = 20L * 1024 * 1024;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly UTF8Encoding StrictUtf8NoBom = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// ส่งออกตอนเดียวเป็นไฟล์ .txt แบบ Streaming Atomic
    /// </summary>
    public static async Task ExportChapterAsync(string filePath, Chapter chapter, CancellationToken cancellationToken = default)
    {
        string title = chapter.Title ?? string.Empty;
        string body = chapter.TranslatedText ?? string.Empty;
        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            await using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                await writer.WriteLineAsync(title.AsMemory(), cancellationToken);
                await writer.WriteLineAsync(new string('=', title.Length).AsMemory(), cancellationToken);
                await writer.WriteLineAsync();
                await writer.WriteLineAsync(body.AsMemory(), cancellationToken);
                await writer.FlushAsync(cancellationToken);
            }
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    private static async Task WriteFileAtomicAsync(
        string filePath,
        Func<StreamWriter, CancellationToken, Task> writeBodyAsync,
        CancellationToken cancellationToken)
    {
        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            await using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                await writeBodyAsync(writer, cancellationToken).ConfigureAwait(false);
                await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// ส่งออกบทสรุปของตอนเดียวเป็น .txt หรือ .md แบบ Streaming Atomic
    /// </summary>
    public static Task ExportChapterSummaryAsync(
        string filePath,
        Chapter chapter,
        bool asMarkdown,
        CancellationToken cancellationToken = default)
    {
        string title = chapter.Title ?? string.Empty;
        string summary = string.IsNullOrWhiteSpace(chapter.SummaryText)
            ? (asMarkdown ? "*(ยังไม่มีบทสรุป)*" : "(ยังไม่มีบทสรุป)")
            : chapter.SummaryText.Trim();

        return WriteFileAtomicAsync(filePath, async (writer, ct) =>
        {
            if (asMarkdown)
            {
                await writer.WriteLineAsync($"# {title}".AsMemory(), ct);
                await writer.WriteLineAsync();
                await writer.WriteLineAsync(summary.AsMemory(), ct);
            }
            else
            {
                await writer.WriteLineAsync(title.AsMemory(), ct);
                await writer.WriteLineAsync(new string('=', title.Length).AsMemory(), ct);
                await writer.WriteLineAsync();
                await writer.WriteLineAsync(summary.AsMemory(), ct);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// ส่งออกบทสรุปทั้งเรื่องรวมเป็นไฟล์เดียว (.txt หรือ .md) แบบ Streaming Atomic
    /// </summary>
    public static Task ExportStorySummariesAsync(
        string filePath,
        Story story,
        IEnumerable<Chapter> chapters,
        bool asMarkdown,
        CancellationToken cancellationToken = default)
    {
        string storyTitle = story.Title ?? string.Empty;
        var ordered = chapters.OrderBy(c => c.Ordinal).ToList();

        return WriteFileAtomicAsync(filePath, async (writer, ct) =>
        {
            if (asMarkdown)
            {
                await writer.WriteLineAsync($"# {storyTitle} — บทสรุปเนื้อหา".AsMemory(), ct);
                await writer.WriteLineAsync();
            }
            else
            {
                string header = $"{storyTitle} — บทสรุปเนื้อหา";
                await writer.WriteLineAsync(header.AsMemory(), ct);
                await writer.WriteLineAsync(new string('=', header.Length).AsMemory(), ct);
                await writer.WriteLineAsync();
            }

            foreach (var chap in ordered)
            {
                ct.ThrowIfCancellationRequested();
                string chapTitle = chap.Title ?? string.Empty;
                string summary = string.IsNullOrWhiteSpace(chap.SummaryText)
                    ? (asMarkdown ? "*(ยังไม่มีบทสรุป)*" : "(ยังไม่มีบทสรุป)")
                    : chap.SummaryText.Trim();

                if (asMarkdown)
                {
                    await writer.WriteLineAsync($"## {chapTitle}".AsMemory(), ct);
                    await writer.WriteLineAsync();
                    await writer.WriteLineAsync(summary.AsMemory(), ct);
                    await writer.WriteLineAsync();
                }
                else
                {
                    await writer.WriteLineAsync($"--- {chapTitle} ---".AsMemory(), ct);
                    await writer.WriteLineAsync();
                    await writer.WriteLineAsync(summary.AsMemory(), ct);
                    await writer.WriteLineAsync();
                    await writer.WriteLineAsync();
                }
            }
        }, cancellationToken);
    }

    /// <summary>
    /// ส่งออกทั้งเรื่องรวมเป็นไฟล์เดียว .txt แบบ Streaming Atomic
    /// </summary>
    public static async Task ExportStorySingleFileAsync(
        string filePath,
        Story story,
        IEnumerable<Chapter> chapters,
        CancellationToken cancellationToken = default)
    {
        string storyTitle = story.Title ?? string.Empty;
        var ordered = chapters.OrderBy(c => c.Ordinal).ToList();
        string tempPath = $"{filePath}.{Guid.NewGuid():N}.tmp";

        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            await using (var writer = new StreamWriter(fs, Utf8NoBom))
            {
                await writer.WriteLineAsync(storyTitle.AsMemory(), cancellationToken);
                await writer.WriteLineAsync(new string('=', storyTitle.Length).AsMemory(), cancellationToken);
                await writer.WriteLineAsync();

                foreach (var chap in ordered)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string chapTitle = chap.Title ?? string.Empty;
                    string chapBody = chap.TranslatedText ?? string.Empty;
                    await writer.WriteLineAsync($"--- {chapTitle} ---".AsMemory(), cancellationToken);
                    await writer.WriteLineAsync();
                    await writer.WriteLineAsync(chapBody.AsMemory(), cancellationToken);
                    await writer.WriteLineAsync();
                    await writer.WriteLineAsync();
                }

                await writer.FlushAsync(cancellationToken);
            }
            File.Move(tempPath, filePath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
    }

    /// <summary>
    /// นำเข้าไฟล์ .txt (1 ไฟล์ = 1 ตอน) พร้อมจำกัดขนาดและรองรับ UTF-8 / Thai Windows-874 อัตโนมัติ
    /// </summary>
    public static async Task<Chapter> ImportChapterFromFileAsync(
        string filePath,
        long storyId,
        int nextOrdinal,
        string? storyTitle = null,
        CancellationToken cancellationToken = default)
    {
        var fi = new FileInfo(filePath);
        if (fi.Length > MaxTxtImportBytes)
        {
            throw new NotSupportedException("ไฟล์ข้อความมีขนาดใหญ่เกิน 20 MB");
        }

        byte[] bytes = await File.ReadAllBytesAsync(filePath, cancellationToken);
        string content = DecodeTextFileBytes(bytes);
        string fileNameWithoutExt = Path.GetFileNameWithoutExtension(filePath);
        string title = SmartChapterNaming.ResolveTitle(fileNameWithoutExt, content, nextOrdinal, storyTitle);

        return new Chapter
        {
            StoryId = storyId,
            Ordinal = nextOrdinal,
            Title = title,
            OriginalText = content,
            TranslatedText = string.Empty,
            Status = ChapterStatus.NotTranslated
        };
    }

    private static string DecodeTextFileBytes(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        try
        {
            return StrictUtf8NoBom.GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return WebChapterImportService.DecodeWindows874(bytes, bytes.Length);
        }
    }
}
