using System.Collections.Generic;
using System.IO;
using NovelTranslator.Core.Glossary;
using NovelTranslator.Core.Models;
using Xunit;

namespace NovelTranslator.Tests;

public class GlossaryServiceTests
{
    [Fact]
    public void FindMatchingEntries_MatchesPresentTerms_IgnoresAbsent()
    {
        var entries = new List<GlossaryEntry>
        {
            new() { SourceTerm = "Arthur", TargetTerm = "อาเธอร์", Category = GlossaryCategory.Person },
            new() { SourceTerm = "Excalibur", TargetTerm = "เอ็กซ์คาลิเบอร์", Category = GlossaryCategory.Term },
            new() { SourceTerm = "Camelot", TargetTerm = "คาเมล็อต", Category = GlossaryCategory.Location }
        };

        string text = "Arthur unsheathed his legendary sword Excalibur in the battlefield.";
        var matched = GlossaryService.FindMatchingEntries(text, entries);

        Assert.Equal(2, matched.Count);
        Assert.Contains(matched, m => m.SourceTerm == "Arthur");
        Assert.Contains(matched, m => m.SourceTerm == "Excalibur");
        Assert.DoesNotContain(matched, m => m.SourceTerm == "Camelot");
    }

    [Fact]
    public void FindMatchingEntries_RespectsWordBoundariesForAsciiTerms()
    {
        var entries = new List<GlossaryEntry>
        {
            new() { SourceTerm = "cat", TargetTerm = "แมว", Category = GlossaryCategory.Term }
        };

        var matched = GlossaryService.FindMatchingEntries("A caterpillar crawled across the leaf.", entries);
        Assert.Empty(matched);

        // Should still match a later whole-word occurrence after an earlier substring miss
        var matchedLater = GlossaryService.FindMatchingEntries("A caterpillar crawled beside the Cat.", entries);
        Assert.Single(matchedLater);
        Assert.Equal("cat", matchedLater[0].SourceTerm);
    }

    [Fact]
    public void ExportAndImportCsv_RoundTrip_PreservesData()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"test_glossary_{Path.GetRandomFileName()}.csv");
        try
        {
            var original = new List<GlossaryEntry>
            {
                new() { SourceTerm = "Mana", TargetTerm = "มานา", Category = GlossaryCategory.Term, Notes = "พลังเวท" },
                new() { SourceTerm = "Alice", TargetTerm = "อลิซ", Category = GlossaryCategory.Person, Notes = "นางเอก" }
            };

            GlossaryService.ExportToCsv(tempFile, original);
            Assert.True(File.Exists(tempFile));

            var imported = GlossaryService.ImportFromCsv(tempFile, storyId: 1);
            Assert.Equal(2, imported.Count);
            Assert.Equal("Mana", imported[0].SourceTerm);
            Assert.Equal("มานา", imported[0].TargetTerm);
            Assert.Equal(GlossaryCategory.Term, imported[0].Category);
            Assert.Equal("พลังเวท", imported[0].Notes);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public void ExportAndImportCsv_RoundTrip_PreservesMultilineNotes()
    {
        string tempFile = Path.Combine(Path.GetTempPath(), $"test_glossary_ml_{Path.GetRandomFileName()}.csv");
        try
        {
            var original = new List<GlossaryEntry>
            {
                new() { SourceTerm = "Mana", TargetTerm = "มานา", Category = GlossaryCategory.Term, Notes = "บรรทัด 1\nบรรทัด 2 \"อ้างอิง\"" },
                new() { SourceTerm = "Alice", TargetTerm = "อลิซ", Category = GlossaryCategory.Person, Notes = "นางเอก" }
            };

            GlossaryService.ExportToCsv(tempFile, original);
            var imported = GlossaryService.ImportFromCsv(tempFile, storyId: 1);

            Assert.Equal(2, imported.Count);
            Assert.Equal("Mana", imported[0].SourceTerm);
            Assert.Equal("บรรทัด 1\nบรรทัด 2 \"อ้างอิง\"", imported[0].Notes);
            Assert.Equal("Alice", imported[1].SourceTerm);
            Assert.Equal("นางเอก", imported[1].Notes);
        }
        finally
        {
            if (File.Exists(tempFile)) File.Delete(tempFile);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task GlossaryViewModel_ImportCsvAsync_DeduplicatesAndUpdatesExistingTerms()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"test_gl_vm_{Path.GetRandomFileName()}.db");
        string csvPath = Path.Combine(Path.GetTempPath(), $"test_gl_vm_{Path.GetRandomFileName()}.csv");
        try
        {
            var db = new NovelTranslator.Core.Data.NovelDatabase(dbPath);
            db.Initialize();
            var repo = new NovelTranslator.Core.Data.NovelRepository(db);
            var story = new Story { Title = "CSV Story" };
            story.Id = await repo.InsertStoryAsync(story);

            await repo.InsertGlossaryEntryAsync(new GlossaryEntry
            {
                StoryId = story.Id,
                SourceTerm = "Arthur",
                TargetTerm = "อาเธอร์เดิม",
                Category = GlossaryCategory.Person
            });

            var vm = new NovelTranslator.App.ViewModels.GlossaryViewModel(repo, story);
            await vm.LoadEntriesAsync();

            File.WriteAllText(csvPath, "SourceTerm,TargetTerm,Category,Notes\nArthur,อาเธอร์ใหม่,Person,อัปเดต\nExcalibur,เอ็กซ์คาลิเบอร์,Term,ดาบ\nexcalibur,เอ็กซ์คาลิเบอร์ 2,Term,ล่าสุด\n");

            await vm.ImportCsvAsync(csvPath);

            var all = await repo.GetGlossaryByStoryAsync(story.Id);
            Assert.Equal(2, all.Count);
            Assert.Equal("อาเธอร์ใหม่", all.Find(e => e.SourceTerm == "Arthur")!.TargetTerm);
            Assert.Equal("เอ็กซ์คาลิเบอร์ 2", all.Find(e => e.SourceTerm.Equals("Excalibur", System.StringComparison.OrdinalIgnoreCase))!.TargetTerm);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task GlossaryViewModel_EditEntry_MergesWhenRenamedToExistingSourceTerm()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"test_gl_dup_{Path.GetRandomFileName()}.db");
        try
        {
            var db = new NovelTranslator.Core.Data.NovelDatabase(dbPath);
            db.Initialize();
            var repo = new NovelTranslator.Core.Data.NovelRepository(db);
            var story = new Story { Title = "Dup Story" };
            story.Id = await repo.InsertStoryAsync(story);

            await repo.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Arthur", TargetTerm = "อาเธอร์เดิม", Category = GlossaryCategory.Person });
            await repo.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Artoria", TargetTerm = "อาเธอเรีย", Category = GlossaryCategory.Person });

            var vm = new NovelTranslator.App.ViewModels.GlossaryViewModel(repo, story);
            await vm.LoadEntriesAsync();

            vm.SelectedEntry = System.Linq.Enumerable.First(vm.Entries, e => e.SourceTerm == "Artoria");
            vm.SourceTerm = "Arthur";
            vm.TargetTerm = "อาเธอร์ที่แก้แล้ว";
            await vm.SaveEntryCommand.ExecuteAsync(null);

            var all = await repo.GetGlossaryByStoryAsync(story.Id);
            Assert.Single(all);
            Assert.Equal("อาเธอร์ที่แก้แล้ว", all[0].TargetTerm);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }

    [Fact]
    public async System.Threading.Tasks.Task GlossaryViewModel_CategoryFilterAndMultiDelete_RespectsConfirmationAndRemovesEntries()
    {
        string dbPath = Path.Combine(Path.GetTempPath(), $"test_gl_multi_{Path.GetRandomFileName()}.db");
        try
        {
            var db = new NovelTranslator.Core.Data.NovelDatabase(dbPath);
            db.Initialize();
            var repo = new NovelTranslator.Core.Data.NovelRepository(db);
            var story = new Story { Title = "Multi Delete Story" };
            story.Id = await repo.InsertStoryAsync(story);

            await repo.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Arthur", TargetTerm = "อาเธอร์", Category = GlossaryCategory.Person });
            await repo.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Camelot", TargetTerm = "คาเมล็อต", Category = GlossaryCategory.Location });
            await repo.InsertGlossaryEntryAsync(new GlossaryEntry { StoryId = story.Id, SourceTerm = "Excalibur", TargetTerm = "เอ็กซ์คาลิเบอร์", Category = GlossaryCategory.Term });

            var vm = new NovelTranslator.App.ViewModels.GlossaryViewModel(repo, story);
            await vm.LoadEntriesAsync();
            Assert.Equal(3, vm.Entries.Count);

            // กรองตามประเภท
            vm.SelectedFilterCategoryIndex = 1; // Person
            Assert.Single(vm.Entries);
            Assert.Equal("Arthur", vm.Entries[0].SourceTerm);

            vm.SelectedFilterCategoryIndex = 2; // Location
            Assert.Single(vm.Entries);
            Assert.Equal("Camelot", vm.Entries[0].SourceTerm);

            vm.SelectedFilterCategoryIndex = 0; // All
            Assert.Equal(3, vm.Entries.Count);

            // เลือก 2 คำและยกเลิกยืนยัน -> ต้องยังไม่ถูกลบ
            var toDelete = System.Linq.Enumerable.Take(vm.Entries, 2).ToList();
            vm.SetSelectedEntries(toDelete);
            Assert.Null(vm.SelectedEntry);
            Assert.True(vm.CanDeleteSelected);
            Assert.Equal("ลบที่เลือก (2 คำ)", vm.DeleteButtonText);

            bool confirmAsked = false;
            vm.RequestConfirmDialog = _ => { confirmAsked = true; return System.Threading.Tasks.Task.FromResult(false); };
            await vm.DeleteEntryCommand.ExecuteAsync(null);
            Assert.True(confirmAsked);
            Assert.Equal(3, (await repo.GetGlossaryByStoryAsync(story.Id)).Count);

            // ยืนยันลบหลายคำ -> เหลือ 1 คำ
            vm.RequestConfirmDialog = _ => System.Threading.Tasks.Task.FromResult(true);
            await vm.DeleteEntryCommand.ExecuteAsync(null);
            var afterMulti = await repo.GetGlossaryByStoryAsync(story.Id);
            Assert.Single(afterMulti);
            Assert.Empty(vm.SelectedEntries);

            // ลบคำเดียว -> ไม่ต้องถามยืนยัน
            bool askedSingle = false;
            vm.RequestConfirmDialog = _ => { askedSingle = true; return System.Threading.Tasks.Task.FromResult(true); };
            vm.SetSelectedEntries(new[] { vm.Entries[0] });
            Assert.Equal("ลบคำนี้", vm.DeleteButtonText);
            await vm.DeleteEntryCommand.ExecuteAsync(null);
            Assert.False(askedSingle);
            Assert.Empty(await repo.GetGlossaryByStoryAsync(story.Id));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(dbPath)) File.Delete(dbPath);
        }
    }
}
