using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using Microsoft.Data.Sqlite;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Data;

public class NovelRepository
{
    private static readonly SemaphoreSlim GlossaryWriteLock = new(1, 1);
    private readonly NovelDatabase _database;

    public NovelRepository(NovelDatabase database)
    {
        _database = database;
    }

    private Task<T> RunDbAsync<T>(Func<SqliteConnection, Task<T>> action) => Task.Run(async () =>
    {
        using var conn = _database.CreateConnection();
        return await action(conn).ConfigureAwait(false);
    });

    private Task RunDbAsync(Func<SqliteConnection, Task> action) => Task.Run(async () =>
    {
        using var conn = _database.CreateConnection();
        await action(conn).ConfigureAwait(false);
    });

    // ================= Stories =================

    public Task<List<Story>> GetAllStoriesAsync() => RunDbAsync(async conn =>
    {
        var stories = await conn.QueryAsync<Story>("SELECT * FROM Stories ORDER BY Id DESC");
        return stories.ToList();
    });

    public Task<Story?> GetStoryByIdAsync(long id) => RunDbAsync(conn =>
        conn.QuerySingleOrDefaultAsync<Story>("SELECT * FROM Stories WHERE Id = @Id", new { Id = id }));

    public async Task<long> InsertStoryAsync(Story story)
    {
        const string sql = @"
            INSERT INTO Stories (Title, SourceLang, TargetLang, StyleNotes, CreatedAt)
            VALUES (@Title, @SourceLang, @TargetLang, @StyleNotes, @CreatedAt);
            SELECT last_insert_rowid();";
        story.Id = await RunDbAsync(conn => conn.ExecuteScalarAsync<long>(sql, story));
        return story.Id;
    }

    public Task UpdateStoryAsync(Story story) => RunDbAsync(conn =>
    {
        const string sql = @"
            UPDATE Stories
            SET Title = @Title, SourceLang = @SourceLang, TargetLang = @TargetLang, StyleNotes = @StyleNotes
            WHERE Id = @Id";
        return conn.ExecuteAsync(sql, story);
    });

    public Task DeleteStoryAsync(long id) => RunDbAsync(conn =>
        conn.ExecuteAsync("DELETE FROM Stories WHERE Id = @Id", new { Id = id }));

    public Task<List<StoryCardStats>> GetAllStoryCardStatsAsync() => RunDbAsync(async conn =>
    {
        const string sql = @"
            SELECT StoryId,
                   COUNT(*) AS TotalChapters,
                   COALESCE(SUM(CASE WHEN Status IN (2, 3) THEN 1 ELSE 0 END), 0) AS TranslatedChapters,
                   COALESCE(SUM(CASE WHEN SummaryStatus IN (2, 3) THEN 1 ELSE 0 END), 0) AS SummarizedChapters,
                   MAX(UpdatedAt) AS LastUpdatedAt
            FROM Chapters
            GROUP BY StoryId;";
        var stats = await conn.QueryAsync<StoryCardStats>(sql);
        return stats.ToList();
    });

    // ================= Chapters =================

    public Task<List<Chapter>> GetChaptersByStoryAsync(long storyId) => RunDbAsync(async conn =>
    {
        var chapters = await conn.QueryAsync<Chapter>(
            "SELECT * FROM Chapters WHERE StoryId = @StoryId ORDER BY Ordinal ASC",
            new { StoryId = storyId });
        return chapters.ToList();
    });

    public async Task<List<Chapter>> GetChapterSummariesByStoryAsync(long storyId, string? defaultPlaceholderText = null)
    {
        string placeholder = defaultPlaceholderText?.Trim() ?? string.Empty;
        var chapters = await RunDbAsync(async conn =>
        {
            const string sql = @"
                SELECT Id, StoryId, Ordinal, Title, Status, SummaryStatus, UpdatedAt,
                       CASE WHEN OriginalText IS NOT NULL AND TRIM(OriginalText) != ''
                                 AND (@Placeholder = '' OR TRIM(OriginalText) != @Placeholder)
                            THEN 1 ELSE 0 END AS HasOriginalContentSummary,
                       CASE WHEN TranslatedText IS NOT NULL AND TRIM(TranslatedText) != ''
                            THEN 1 ELSE 0 END AS HasTranslatedContentSummary,
                       CASE WHEN SummaryText IS NOT NULL AND TRIM(SummaryText) != ''
                            THEN 1 ELSE 0 END AS HasSummaryContentSummary
                FROM Chapters
                WHERE StoryId = @StoryId
                ORDER BY Ordinal ASC";
            return (await conn.QueryAsync<Chapter>(sql, new { StoryId = storyId, Placeholder = placeholder })).ToList();
        });
        foreach (var c in chapters)
        {
            c.IsContentLoaded = false;
        }
        return chapters;
    }

    public Task<int> GetMaxChapterOrdinalAsync(long storyId) => RunDbAsync(conn =>
        conn.ExecuteScalarAsync<int>(
            "SELECT COALESCE(MAX(Ordinal), 0) FROM Chapters WHERE StoryId = @StoryId",
            new { StoryId = storyId }));

    public Task<Chapter?> GetChapterByIdAsync(long id) => RunDbAsync(conn =>
        conn.QuerySingleOrDefaultAsync<Chapter>("SELECT * FROM Chapters WHERE Id = @Id", new { Id = id }));

    public Task<Chapter?> GetPreviousTranslatedChapterAsync(long storyId, int currentOrdinal) => RunDbAsync(conn =>
    {
        const string sql = @"
            SELECT * FROM Chapters
            WHERE StoryId = @StoryId 
              AND Ordinal = @CurrentOrdinal - 1 
              AND Status IN (2, 3)
              AND TranslatedText IS NOT NULL 
              AND TRIM(TranslatedText) != ''
            LIMIT 1";
        return conn.QueryFirstOrDefaultAsync<Chapter>(sql, new { StoryId = storyId, CurrentOrdinal = currentOrdinal });
    });

    public async Task<long> InsertChapterAsync(Chapter chapter)
    {
        const string sql = @"
            INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, SummaryText, SummaryStatus, UpdatedAt)
            VALUES (@StoryId, @Ordinal, @Title, @OriginalText, @TranslatedText, @Status, @SummaryText, @SummaryStatus, @UpdatedAt);
            SELECT last_insert_rowid();";
        chapter.Id = await RunDbAsync(conn => conn.ExecuteScalarAsync<long>(sql, chapter));
        return chapter.Id;
    }

    public Task UpdateChapterAsync(Chapter chapter)
    {
        chapter.UpdatedAt = DateTime.UtcNow;
        const string sql = @"
            UPDATE Chapters
            SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                TranslatedText = @TranslatedText, Status = @Status,
                SummaryText = @SummaryText, SummaryStatus = @SummaryStatus, UpdatedAt = @UpdatedAt
            WHERE Id = @Id";
        return RunDbAsync(conn => conn.ExecuteAsync(sql, chapter));
    }

    public Task UpdateChapterStatusAsync(long chapterId, ChapterStatus status)
    {
        DateTime now = DateTime.UtcNow;
        return RunDbAsync(conn => conn.ExecuteAsync(
            "UPDATE Chapters SET Status = @Status, UpdatedAt = @UpdatedAt WHERE Id = @Id",
            new { Id = chapterId, Status = (int)status, UpdatedAt = now }));
    }

    public Task UpdateChapterSummaryAsync(long chapterId, string summaryText, SummaryStatus status)
    {
        DateTime now = DateTime.UtcNow;
        return RunDbAsync(conn => conn.ExecuteAsync(
            "UPDATE Chapters SET SummaryText = @SummaryText, SummaryStatus = @SummaryStatus, UpdatedAt = @UpdatedAt WHERE Id = @Id",
            new { Id = chapterId, SummaryText = summaryText ?? string.Empty, SummaryStatus = (int)status, UpdatedAt = now }));
    }

    public Task UpdateChapterSummaryStatusAsync(long chapterId, SummaryStatus status)
    {
        DateTime now = DateTime.UtcNow;
        return RunDbAsync(conn => conn.ExecuteAsync(
            "UPDATE Chapters SET SummaryStatus = @SummaryStatus, UpdatedAt = @UpdatedAt WHERE Id = @Id",
            new { Id = chapterId, SummaryStatus = (int)status, UpdatedAt = now }));
    }

    public Task<List<Chapter>> GetPreviousSummarizedChaptersAsync(long storyId, int currentOrdinal, int count = 2)
    {
        if (count <= 0) return Task.FromResult(new List<Chapter>());
        return RunDbAsync(async conn =>
        {
            const string sql = @"
                SELECT Id, StoryId, Ordinal, Title, SummaryText, SummaryStatus, UpdatedAt
                FROM Chapters
                WHERE StoryId = @StoryId
                  AND Ordinal < @CurrentOrdinal
                  AND SummaryStatus IN (2, 3)
                  AND SummaryText IS NOT NULL
                  AND TRIM(SummaryText) != ''
                ORDER BY Ordinal DESC
                LIMIT @Count;";
            var rows = (await conn.QueryAsync<Chapter>(sql, new { StoryId = storyId, CurrentOrdinal = currentOrdinal, Count = count })).ToList();
            rows.Reverse();
            return rows;
        });
    }

    public Task<List<Chapter>> GetChapterSummariesForTimelineAsync(long storyId) => RunDbAsync(async conn =>
    {
        const string sql = @"
            SELECT Id, StoryId, Ordinal, Title, SummaryText, SummaryStatus, UpdatedAt
            FROM Chapters
            WHERE StoryId = @StoryId
            ORDER BY Ordinal ASC;";
        var rows = await conn.QueryAsync<Chapter>(sql, new { StoryId = storyId });
        return rows.ToList();
    });

    public Task UpdateChapterTitleAsync(long chapterId, string title)
    {
        DateTime now = DateTime.UtcNow;
        return RunDbAsync(conn => conn.ExecuteAsync(
            "UPDATE Chapters SET Title = @Title, UpdatedAt = @UpdatedAt WHERE Id = @Id",
            new { Id = chapterId, Title = title, UpdatedAt = now }));
    }

    public Task UpdateChapterOrdinalsAsync(IEnumerable<(long Id, int Ordinal)> ordinals)
    {
        var updates = ordinals.ToList();
        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);
            foreach (var (id, ord) in updates)
            {
                await conn.ExecuteAsync(
                    "UPDATE Chapters SET Ordinal = @Ordinal WHERE Id = @Id",
                    new { Id = id, Ordinal = ord },
                    transaction);
            }
            transaction.Commit();
        });
    }

    public Task DeleteChapterAsync(long id) => RunDbAsync(conn =>
        conn.ExecuteAsync("DELETE FROM Chapters WHERE Id = @Id", new { Id = id }));

    public Task DeleteChaptersAsync(IEnumerable<long> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return Task.CompletedTask;

        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);
            await conn.ExecuteAsync(
                "DELETE FROM Chapters WHERE Id = @Id",
                idList.Select(id => new { Id = id }),
                transaction);
            transaction.Commit();
        });
    }

    public Task InsertChaptersBatchAsync(IEnumerable<Chapter> chapters)
    {
        var list = chapters.ToList();
        if (list.Count == 0) return Task.CompletedTask;

        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);
            const string sql = @"
                INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, SummaryText, SummaryStatus, UpdatedAt)
                VALUES (@StoryId, @Ordinal, @Title, @OriginalText, @TranslatedText, @Status, @SummaryText, @SummaryStatus, @UpdatedAt);
                SELECT last_insert_rowid();";
            foreach (var chapter in list)
            {
                chapter.Id = await conn.ExecuteScalarAsync<long>(sql, chapter, transaction);
            }
            transaction.Commit();
        });
    }

    public async Task<long> RestoreChapterWithChunksAsync(Chapter chapter, IEnumerable<ChapterChunk> chunks)
    {
        var chunkList = chunks.ToList();
        long newChapterId = await RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);

            const string insertChapterSql = @"
                INSERT INTO Chapters (StoryId, Ordinal, Title, OriginalText, TranslatedText, Status, SummaryText, SummaryStatus, UpdatedAt)
                VALUES (@StoryId, @Ordinal, @Title, @OriginalText, @TranslatedText, @Status, @SummaryText, @SummaryStatus, @UpdatedAt);
                SELECT last_insert_rowid();";
            long chapterId = await conn.ExecuteScalarAsync<long>(insertChapterSql, chapter, transaction);

            const string insertChunkSql = @"
                INSERT INTO ChapterChunks (ChapterId, ChunkIndex, SourceText, TranslatedText, IsCompleted, HasWarning, WarningMessage)
                VALUES (@ChapterId, @ChunkIndex, @SourceText, @TranslatedText, @IsCompleted, @HasWarning, @WarningMessage)";
            foreach (var chunk in chunkList)
            {
                chunk.ChapterId = chapterId;
                await conn.ExecuteAsync(insertChunkSql, new
                {
                    ChapterId = chapterId,
                    chunk.ChunkIndex,
                    chunk.SourceText,
                    chunk.TranslatedText,
                    IsCompleted = chunk.IsCompleted ? 1 : 0,
                    HasWarning = chunk.HasWarning ? 1 : 0,
                    chunk.WarningMessage
                }, transaction);
            }

            transaction.Commit();
            return chapterId;
        });

        chapter.Id = newChapterId;
        return newChapterId;
    }

    // ================= Chapter Chunks (สำหรับการ Optimize แปลต่อจากจุดค้าง) =================

    public Task<List<ChapterChunk>> GetChunksByChapterAsync(long chapterId) => RunDbAsync(async conn =>
    {
        var chunks = await conn.QueryAsync<ChapterChunk>(
            "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
            new { ChapterId = chapterId });
        return chunks.ToList();
    });

    public Task SaveChunksAsync(long chapterId, List<string> chunkTexts, bool forceReset = false)
    {
        var sourcesSnapshot = chunkTexts.ToList();
        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);

            // ดึง chunks เดิมของตอนนี้มาตรวจสอบว่ามีส่วนใดที่แปลเสร็จแล้วบ้าง
            var existingChunks = (await conn.QueryAsync<ChapterChunk>(
                "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
                new { ChapterId = chapterId },
                transaction)).ToList();

            var byIndexAndSource = new Dictionary<(int ChunkIndex, string SourceText), ChapterChunk>(existingChunks.Count);
            var unusedBySource = new Dictionary<string, Queue<ChapterChunk>>(StringComparer.Ordinal);
            var fallbackBySource = new Dictionary<string, ChapterChunk>(StringComparer.Ordinal);
            var usedIds = new HashSet<long>();

            if (!forceReset)
            {
                foreach (var existing in existingChunks)
                {
                    if (!existing.IsCompleted) continue;
                    byIndexAndSource.TryAdd((existing.ChunkIndex, existing.SourceText), existing);
                    if (!unusedBySource.TryGetValue(existing.SourceText, out var q))
                    {
                        q = new Queue<ChapterChunk>();
                        unusedBySource[existing.SourceText] = q;
                    }
                    q.Enqueue(existing);
                    fallbackBySource.TryAdd(existing.SourceText, existing);
                }
            }

            // ล้าง chunks เก่าของตอนนี้ออกก่อนสร้างใหม่
            await conn.ExecuteAsync(
                "DELETE FROM ChapterChunks WHERE ChapterId = @ChapterId",
                new { ChapterId = chapterId },
                transaction);

            const string sql = @"
                INSERT INTO ChapterChunks (ChapterId, ChunkIndex, SourceText, TranslatedText, IsCompleted, HasWarning, WarningMessage)
                VALUES (@ChapterId, @ChunkIndex, @SourceText, @TranslatedText, @IsCompleted, @HasWarning, @WarningMessage)";

            for (int i = 0; i < sourcesSnapshot.Count; i++)
            {
                string source = sourcesSnapshot[i];
                ChapterChunk? matched = null;

                if (!forceReset)
                {
                    if (byIndexAndSource.TryGetValue((i, source), out var exact) && usedIds.Add(exact.Id))
                    {
                        matched = exact;
                    }
                    else if (unusedBySource.TryGetValue(source, out var queue))
                    {
                        while (queue.Count > 0)
                        {
                            var candidate = queue.Dequeue();
                            if (usedIds.Add(candidate.Id))
                            {
                                matched = candidate;
                                break;
                            }
                        }
                    }
                    matched ??= fallbackBySource.GetValueOrDefault(source);
                }

                await conn.ExecuteAsync(sql, new
                {
                    ChapterId = chapterId,
                    ChunkIndex = i,
                    SourceText = source,
                    TranslatedText = matched?.TranslatedText ?? string.Empty,
                    IsCompleted = matched != null ? 1 : 0,
                    HasWarning = matched is { HasWarning: true } ? 1 : 0,
                    WarningMessage = matched?.WarningMessage ?? string.Empty
                }, transaction);
            }

            transaction.Commit();
        });
    }

    public Task UpdateChunkAsync(ChapterChunk chunk) => RunDbAsync(conn =>
    {
        const string sql = @"
            UPDATE ChapterChunks
            SET TranslatedText = @TranslatedText, IsCompleted = @IsCompleted,
                HasWarning = @HasWarning, WarningMessage = @WarningMessage
            WHERE Id = @Id";
        return conn.ExecuteAsync(sql, chunk);
    });

    public Task SaveChunkProgressAsync(
        long chunkId,
        string chunkTranslatedText,
        bool isCompleted,
        bool hasWarning,
        string warningMessage,
        long chapterId,
        string chapterTranslatedText,
        ChapterStatus chapterStatus)
    {
        DateTime now = DateTime.UtcNow;
        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);

            const string chunkSql = @"
                UPDATE ChapterChunks
                SET TranslatedText = @TranslatedText, IsCompleted = @IsCompleted,
                    HasWarning = @HasWarning, WarningMessage = @WarningMessage
                WHERE Id = @Id";
            await conn.ExecuteAsync(chunkSql, new
            {
                Id = chunkId,
                TranslatedText = chunkTranslatedText,
                IsCompleted = isCompleted ? 1 : 0,
                HasWarning = hasWarning ? 1 : 0,
                WarningMessage = warningMessage
            }, transaction);

            const string chapterSql = @"
                UPDATE Chapters
                SET TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
                WHERE Id = @Id";
            await conn.ExecuteAsync(chapterSql, new
            {
                Id = chapterId,
                TranslatedText = chapterTranslatedText,
                Status = (int)chapterStatus,
                UpdatedAt = now
            }, transaction);

            transaction.Commit();
        });
    }

    // ================= Glossary =================

    public Task<List<GlossaryEntry>> GetGlossaryByStoryAsync(long storyId) => RunDbAsync(async conn =>
    {
        var entries = await conn.QueryAsync<GlossaryEntry>(
            "SELECT * FROM GlossaryEntries WHERE StoryId = @StoryId ORDER BY Id DESC",
            new { StoryId = storyId });
        return entries.ToList();
    });

    public async Task<long> InsertGlossaryEntryAsync(GlossaryEntry entry)
    {
        entry.SourceTerm = entry.SourceTerm?.Trim() ?? string.Empty;
        entry.TargetTerm ??= string.Empty;
        entry.Notes ??= string.Empty;
        const string sql = @"
            INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm, Category, Notes)
            VALUES (@StoryId, @SourceTerm, @TargetTerm, @Category, @Notes);
            SELECT last_insert_rowid();";
        entry.Id = await RunDbAsync(conn => conn.ExecuteScalarAsync<long>(sql, entry));
        return entry.Id;
    }

    public Task UpdateGlossaryEntryAsync(GlossaryEntry entry)
    {
        entry.SourceTerm = entry.SourceTerm?.Trim() ?? string.Empty;
        entry.TargetTerm ??= string.Empty;
        entry.Notes ??= string.Empty;
        const string sql = @"
            UPDATE GlossaryEntries
            SET SourceTerm = @SourceTerm, TargetTerm = @TargetTerm, Category = @Category, Notes = @Notes
            WHERE Id = @Id";
        return RunDbAsync(conn => conn.ExecuteAsync(sql, entry));
    }

    public Task DeleteGlossaryEntryAsync(long id) => RunDbAsync(conn =>
        conn.ExecuteAsync("DELETE FROM GlossaryEntries WHERE Id = @Id", new { Id = id }));

    public Task DeleteGlossaryEntriesAsync(IEnumerable<long> ids)
    {
        var idList = ids.Distinct().ToList();
        if (idList.Count == 0) return Task.CompletedTask;

        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);
            await conn.ExecuteAsync(
                "DELETE FROM GlossaryEntries WHERE Id = @Id",
                idList.Select(id => new { Id = id }),
                transaction);
            transaction.Commit();
        });
    }

    public Task BulkInsertGlossaryEntriesAsync(IEnumerable<GlossaryEntry> entries)
        => BulkInsertUniqueGlossaryEntriesAsync(entries);

    public async Task<List<GlossaryEntry>> BulkInsertUniqueGlossaryEntriesAsync(IEnumerable<GlossaryEntry> entries)
    {
        var entryList = entries.ToList();
        if (entryList.Count == 0) return new List<GlossaryEntry>();

        await GlossaryWriteLock.WaitAsync();
        try
        {
            return await RunDbAsync(async conn =>
            {
                var inserted = new List<GlossaryEntry>();
                using var transaction = conn.BeginTransaction(deferred: false);

                var existingByStory = new Dictionary<long, HashSet<string>>();
                foreach (var storyId in entryList.Select(e => e.StoryId).Distinct())
                {
                    var terms = await conn.QueryAsync<string>(
                        "SELECT SourceTerm FROM GlossaryEntries WHERE StoryId = @StoryId",
                        new { StoryId = storyId },
                        transaction);
                    existingByStory[storyId] = new HashSet<string>(
                        terms.Select(t => t.Trim()).Where(t => !string.IsNullOrEmpty(t)),
                        StringComparer.OrdinalIgnoreCase);
                }

                const string sql = @"
                    INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm, Category, Notes)
                    VALUES (@StoryId, @SourceTerm, @TargetTerm, @Category, @Notes);
                    SELECT last_insert_rowid();";

                foreach (var entry in entryList)
                {
                    string key = entry.SourceTerm?.Trim() ?? string.Empty;
                    if (string.IsNullOrEmpty(key)) continue;

                    if (!existingByStory.TryGetValue(entry.StoryId, out var seen))
                    {
                        seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        existingByStory[entry.StoryId] = seen;
                    }
                    if (!seen.Add(key)) continue;

                    entry.SourceTerm = key;
                    entry.TargetTerm ??= string.Empty;
                    entry.Notes ??= string.Empty;
                    entry.Id = await conn.ExecuteScalarAsync<long>(sql, entry, transaction);
                    inserted.Add(entry);
                }

                transaction.Commit();
                return inserted;
            });
        }
        finally
        {
            GlossaryWriteLock.Release();
        }
    }

    public async Task<(int UpdatedCount, List<GlossaryEntry> Inserted)> BulkUpsertGlossaryEntriesAsync(
        IEnumerable<GlossaryEntry> toUpdate,
        IEnumerable<GlossaryEntry> toInsert)
    {
        var updateList = toUpdate.ToList();
        var insertList = toInsert.ToList();
        if (updateList.Count == 0 && insertList.Count == 0)
        {
            return (0, new List<GlossaryEntry>());
        }

        await GlossaryWriteLock.WaitAsync();
        try
        {
            return await RunDbAsync(async conn =>
            {
                int updatedCount = 0;
                var inserted = new List<GlossaryEntry>();
                using var transaction = conn.BeginTransaction(deferred: false);

                const string updateSql = @"
                    UPDATE GlossaryEntries
                    SET SourceTerm = @SourceTerm, TargetTerm = @TargetTerm, Category = @Category, Notes = @Notes
                    WHERE Id = @Id";
                foreach (var entry in updateList)
                {
                    entry.SourceTerm = entry.SourceTerm?.Trim() ?? string.Empty;
                    entry.TargetTerm ??= string.Empty;
                    entry.Notes ??= string.Empty;
                    await conn.ExecuteAsync(updateSql, entry, transaction);
                    updatedCount++;
                }

                if (insertList.Count > 0)
                {
                    var existingByStory = new Dictionary<long, HashSet<string>>();
                    foreach (var storyId in insertList.Select(e => e.StoryId).Distinct())
                    {
                        var terms = await conn.QueryAsync<string>(
                            "SELECT SourceTerm FROM GlossaryEntries WHERE StoryId = @StoryId",
                            new { StoryId = storyId },
                            transaction);
                        existingByStory[storyId] = new HashSet<string>(
                            terms.Select(t => t.Trim()).Where(t => !string.IsNullOrEmpty(t)),
                            StringComparer.OrdinalIgnoreCase);
                    }

                    const string insertSql = @"
                        INSERT INTO GlossaryEntries (StoryId, SourceTerm, TargetTerm, Category, Notes)
                        VALUES (@StoryId, @SourceTerm, @TargetTerm, @Category, @Notes);
                        SELECT last_insert_rowid();";
                    foreach (var entry in insertList)
                    {
                        string key = entry.SourceTerm?.Trim() ?? string.Empty;
                        if (string.IsNullOrEmpty(key)) continue;

                        if (!existingByStory.TryGetValue(entry.StoryId, out var seen))
                        {
                            seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            existingByStory[entry.StoryId] = seen;
                        }
                        if (!seen.Add(key)) continue;

                        entry.SourceTerm = key;
                        entry.TargetTerm ??= string.Empty;
                        entry.Notes ??= string.Empty;
                        entry.Id = await conn.ExecuteScalarAsync<long>(insertSql, entry, transaction);
                        inserted.Add(entry);
                    }
                }

                transaction.Commit();
                return (updatedCount, inserted);
            });
        }
        finally
        {
            GlossaryWriteLock.Release();
        }
    }

    public Task ReplaceTranslatedTextInChapterAndChunksAsync(
        Chapter chapter,
        string searchText,
        string replaceText,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
        => ReplaceTranslatedTextInChaptersBatchAsync(new[] { chapter }, searchText, replaceText, comparison);

    public Task ReplaceTranslatedTextInChaptersBatchAsync(
        IEnumerable<Chapter> chapters,
        string searchText,
        string replaceText,
        StringComparison comparison = StringComparison.OrdinalIgnoreCase)
    {
        var chapterList = chapters.ToList();
        if (chapterList.Count == 0) return Task.CompletedTask;

        DateTime now = DateTime.UtcNow;
        foreach (var chapter in chapterList)
        {
            chapter.UpdatedAt = now;
        }

        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);

            const string updateChapterSql = @"
                UPDATE Chapters
                SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                    TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
                WHERE Id = @Id";
            const string updateChunkSql = "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id";

            foreach (var chapter in chapterList)
            {
                await conn.ExecuteAsync(updateChapterSql, chapter, transaction);

                if (!string.IsNullOrEmpty(searchText))
                {
                    var chunks = (await conn.QueryAsync<ChapterChunk>(
                        "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
                        new { ChapterId = chapter.Id },
                        transaction)).ToList();

                    foreach (var chunk in chunks)
                    {
                        if (string.IsNullOrEmpty(chunk.TranslatedText) ||
                            !chunk.TranslatedText.Contains(searchText, comparison))
                        {
                            continue;
                        }

                        string updatedText = chunk.TranslatedText.Replace(searchText, replaceText, comparison);
                        if (!string.Equals(updatedText, chunk.TranslatedText, StringComparison.Ordinal))
                        {
                            await conn.ExecuteAsync(updateChunkSql, new { chunk.Id, TranslatedText = updatedText }, transaction);
                        }
                    }
                }
            }

            transaction.Commit();
        });
    }

    private static string NormalizeLineEndings(string? text)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Replace("\r\n", "\n").Replace('\r', '\n');

    public Task SyncParagraphTranslationAsync(Chapter chapter, string oldParagraph, string newParagraph, int paragraphIndex = -1)
    {
        chapter.UpdatedAt = DateTime.UtcNow;
        string normOld = NormalizeLineEndings(oldParagraph).Trim();
        string normNew = NormalizeLineEndings(newParagraph).Trim();

        return RunDbAsync(async conn =>
        {
            using var transaction = conn.BeginTransaction(deferred: false);

            const string updateChapterSql = @"
                UPDATE Chapters
                SET Title = @Title, Ordinal = @Ordinal, OriginalText = @OriginalText,
                    TranslatedText = @TranslatedText, Status = @Status, UpdatedAt = @UpdatedAt
                WHERE Id = @Id";
            await conn.ExecuteAsync(updateChapterSql, chapter, transaction);

            var chunks = (await conn.QueryAsync<ChapterChunk>(
                "SELECT * FROM ChapterChunks WHERE ChapterId = @ChapterId ORDER BY ChunkIndex ASC",
                new { ChapterId = chapter.Id },
                transaction)).ToList();

            if (chunks.Count == 1)
            {
                await conn.ExecuteAsync(
                    "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id",
                    new { chunks[0].Id, chapter.TranslatedText },
                    transaction);
            }
            else if (chunks.Count > 1)
            {
                bool syncedByIndex = false;
                if (paragraphIndex >= 0)
                {
                    int offset = 0;
                    foreach (var chunk in chunks)
                    {
                        string normChunk = NormalizeLineEndings(chunk.TranslatedText);
                        if (string.IsNullOrEmpty(normChunk)) continue;

                        string[] parts = normChunk.Split(new[] { "\n\n" }, StringSplitOptions.None);
                        if (paragraphIndex >= offset && paragraphIndex < offset + parts.Length)
                        {
                            int localIdx = paragraphIndex - offset;
                            if (string.Equals(parts[localIdx].Trim(), normOld, StringComparison.Ordinal) ||
                                (string.IsNullOrEmpty(normOld) && string.IsNullOrWhiteSpace(parts[localIdx])))
                            {
                                parts[localIdx] = normNew;
                                string updated = string.Join("\n\n", parts);
                                await conn.ExecuteAsync(
                                    "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id",
                                    new { chunk.Id, TranslatedText = updated },
                                    transaction);
                                syncedByIndex = true;
                            }
                            break;
                        }
                        offset += parts.Length;
                    }
                }

                if (!syncedByIndex && !string.IsNullOrEmpty(normOld))
                {
                    foreach (var chunk in chunks)
                    {
                        string normChunk = NormalizeLineEndings(chunk.TranslatedText);
                        int idx = normChunk.IndexOf(normOld, StringComparison.Ordinal);
                        if (idx >= 0)
                        {
                            string updated = normChunk.Remove(idx, normOld.Length).Insert(idx, normNew);
                            await conn.ExecuteAsync(
                                "UPDATE ChapterChunks SET TranslatedText = @TranslatedText WHERE Id = @Id",
                                new { chunk.Id, TranslatedText = updated },
                                transaction);
                            break;
                        }
                    }
                }
            }

            transaction.Commit();
        });
    }

    // ================= FTS5 & Translation Memory =================

    private static bool ContainsLikeWildcard(string text)
        => text.IndexOfAny(new[] { '%', '_' }) >= 0;

    private static bool NeedsSubstringLikeFallback(string text)
    {
        foreach (char c in text)
        {
            if (c is (>= '\u0E00' and <= '\u0EFF') // Thai & Lao
                or (>= '\u1780' and <= '\u17FF')   // Khmer
                or (>= '\u1000' and <= '\u109F')   // Myanmar
                or (>= '\u3040' and <= '\u30FF')   // Japanese Kana
                or (>= '\u3400' and <= '\u9FFF')   // CJK
                or (>= '\uF900' and <= '\uFAFF')   // CJK Compat
                or (>= '\uAC00' and <= '\uD7AF'))  // Hangul
            {
                return true;
            }
        }
        return false;
    }

    private static string EscapeLikePattern(string text)
        => text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    public Task<List<FtsSearchResult>> SearchFtsAsync(long storyId, string queryText, bool searchTranslated = true, int limit = 50)
    {
        if (string.IsNullOrWhiteSpace(queryText)) return Task.FromResult(new List<FtsSearchResult>());

        string cleanQuery = queryText.Replace("\"", "").Replace("\0", "").Trim();
        if (string.IsNullOrWhiteSpace(cleanQuery)) return Task.FromResult(new List<FtsSearchResult>());

        string safeQuery = $"\"{cleanQuery}\"*";
        string columnTarget = searchTranslated ? "TranslatedText" : "OriginalText";

        return RunDbAsync(async conn =>
        {
            if (ContainsLikeWildcard(cleanQuery))
            {
                return await SearchFallbackLikeAsync(conn, storyId, cleanQuery, columnTarget, limit);
            }

            string sql = $@"
                SELECT c.Id AS ChapterId, c.StoryId, c.Title,
                       snippet(Chapters_Fts, {(searchTranslated ? 2 : 1)}, '<b>', '</b>', '...', 15) AS Snippet,
                       Chapters_Fts.rank AS Score
                FROM Chapters_Fts
                INNER JOIN Chapters c ON c.Id = Chapters_Fts.rowid
                WHERE c.StoryId = @StoryId AND Chapters_Fts MATCH @FtsQuery
                ORDER BY Chapters_Fts.rank
                LIMIT @Limit";

            try
            {
                var results = await conn.QueryAsync<FtsSearchResult>(sql, new
                {
                    StoryId = storyId,
                    FtsQuery = $"{columnTarget}:{safeQuery}",
                    Limit = limit
                });

                var list = results.ToList();
                if (list.Count >= limit || !NeedsSubstringLikeFallback(cleanQuery))
                {
                    return list;
                }

                // เสริมด้วย LIKE เฉพาะภาษาที่ไม่มีช่องว่างคั่นคำ (ไทย/ลาว/เขมร/พม่า/CJK) เพื่อให้คำกลางประโยคไม่ตกหล่น
                var fallback = await SearchFallbackLikeAsync(conn, storyId, cleanQuery, columnTarget, limit);
                if (list.Count == 0) return fallback;

                var seenIds = list.Select(r => r.ChapterId).ToHashSet();
                foreach (var item in fallback)
                {
                    if (seenIds.Add(item.ChapterId))
                    {
                        list.Add(item);
                        if (list.Count >= limit) break;
                    }
                }
                return list;
            }
            catch
            {
                return await SearchFallbackLikeAsync(conn, storyId, cleanQuery, columnTarget, limit);
            }
        });
    }

    private static async Task<List<FtsSearchResult>> SearchFallbackLikeAsync(System.Data.IDbConnection conn, long storyId, string queryText, string columnTarget, int limit)
    {
        string escaped = EscapeLikePattern(queryText);
        string likePattern = $"%{escaped}%";
        string fallbackSql = $@"
            SELECT Id AS ChapterId, StoryId, Title,
                   SUBSTR({columnTarget}, MAX(1, INSTR(LOWER({columnTarget}), LOWER(@RawQuery)) - 30), 100) AS Snippet,
                   0.0 AS Score
            FROM Chapters
            WHERE StoryId = @StoryId AND {columnTarget} LIKE @LikePattern ESCAPE '\'
            LIMIT @Limit";

        var fallback = await conn.QueryAsync<FtsSearchResult>(fallbackSql, new
        {
            StoryId = storyId,
            RawQuery = queryText,
            LikePattern = likePattern,
            Limit = limit
        });
        return fallback.ToList();
    }
}

public class FtsSearchResult
{
    public long ChapterId { get; set; }
    public long StoryId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Snippet { get; set; } = string.Empty;
    public double Score { get; set; }
}
