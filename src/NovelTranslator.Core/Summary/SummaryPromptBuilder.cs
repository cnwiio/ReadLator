using System;
using System.Collections.Generic;
using System.Text;
using NovelTranslator.Core.Models;

namespace NovelTranslator.Core.Summary;

public static class SummaryPromptBuilder
{
    public const int MaxPreviousSummaryContextChars = 500;

    public const string DefaultSummarySystemPrompt =
        """
        คุณคือผู้ช่วยสรุปเนื้อหานิยายมืออาชีพ
        หน้าที่ของคุณคืออ่านเนื้อหาของตอนนิยายที่ให้มา (ไม่ว่าต้นฉบับจะเป็นภาษาใด) แล้วสรุปเป็นภาษาไทยที่ถูกต้อง ชัดเจน และอ่านเข้าใจง่าย

        กติกาสำคัญ:
        - สรุปเฉพาะเหตุการณ์ ข้อเท็จจริง ความสัมพันธ์ และรายละเอียดที่ปรากฏในเนื้อหาจริงเท่านั้น ห้ามแต่งเติมหรือคาดเดาเหตุการณ์ที่ไม่มีในตอน
        - ใช้ชื่อตัวละคร สถานที่ และศัพท์เฉพาะให้ตรงตามพจนานุกรม (Glossary) ที่แนบให้เสมอ
        - รักษาลำดับเหตุการณ์ให้ถูกต้องตามเรื่อง และหลีกเลี่ยงการเกริ่นนำหรือลงท้ายนอกเรื่อง (ส่งเฉพาะเนื้อหาบทสรุปทันที)
        """;

    public static string GetStyleInstruction(SummaryStyle style) => style switch
    {
        SummaryStyle.ConciseBullet =>
            """
            รูปแบบผลลัพธ์ที่ต้องการ (กระชับ Bullet):
            1. ขึ้นต้นด้วย "ภาพรวม:" ย่อหน้าสั้น 2-3 บรรทัด สรุปใจความหลักของตอน
            2. ตามด้วยหัวข้อ "เหตุการณ์สำคัญ:" เป็นรายการ Bullet (- ...) ประมาณ 3-7 ข้อ เรียงตามลำดับเวลา กระชับ ชัดเจน
            """,
        SummaryStyle.Narrative =>
            """
            รูปแบบผลลัพธ์ที่ต้องการ (เล่าเรื่องย่อ):
            - เขียนเป็นเรื่องย่อแบบย่อหน้าต่อเนื่อง อ่านลื่นไหลเหมือนเล่าสรุปเหตุการณ์ของตอนตั้งแต่ต้นจนจบ (2-4 ย่อหน้า)
            - ไม่ต้องใช้หัวข้อย่อยหรือ Bullet เน้นเชื่อมโยงเหตุการณ์และอารมณ์ตัวละครสำคัญอย่างกระชับ
            """,
        SummaryStyle.Detailed =>
            """
            รูปแบบผลลัพธ์ที่ต้องการ (ละเอียด):
            แบ่งหัวข้อให้ชัดเจนดังนี้:
            - **ภาพรวมของตอน:** สรุปใจความหลัก 2-4 บรรทัด
            - **ลำดับเหตุการณ์สำคัญ:** ไล่เรียงเหตุการณ์สำคัญทั้งหมดตามลำดับเวลาอย่างครบถ้วน
            - **ตัวละครและความเคลื่อนไหว:** บทบาท การตัดสินใจ หรือความเปลี่ยนแปลงของตัวละครในตอนนี้
            - **ปม / เงื่อนงำสำคัญ:** จุดน่าสนใจ เบาะแส หรือเรื่องค้างคาที่ปูไปสู่ตอนถัดไป (ถ้ามี)
            """,
        _ => GetStyleInstruction(SummaryStyle.ConciseBullet)
    };

    public static string BuildSystemPrompt(
        SummaryStyle style,
        string? storyStyleNotes = null,
        string? customSummaryPrompt = null)
    {
        string basePrompt = string.IsNullOrWhiteSpace(customSummaryPrompt)
            ? DefaultSummarySystemPrompt.Trim()
            : customSummaryPrompt.Trim();

        var sb = new StringBuilder(basePrompt.Length + 512);
        sb.AppendLine(basePrompt);
        sb.AppendLine();
        sb.AppendLine(GetStyleInstruction(style).Trim());

        if (!string.IsNullOrWhiteSpace(storyStyleNotes))
        {
            sb.AppendLine();
            sb.AppendLine($"บริบทสำนวน/แนวเรื่อง (ใช้อ้างอิงโทนและการเรียกชื่อ): {storyStyleNotes.Trim()}");
        }

        return sb.ToString().Trim();
    }

    public static string BuildUserPrompt(
        string chapterTitle,
        string contentText,
        IReadOnlyList<GlossaryEntry> relevantGlossary,
        IReadOnlyList<Chapter> previousSummaries,
        SummaryStyle style)
    {
        var sb = new StringBuilder(contentText.Length + 1024);
        AppendContextSections(sb, relevantGlossary, previousSummaries);

        sb.AppendLine($"[ตอนที่ต้องการสรุป: {(string.IsNullOrWhiteSpace(chapterTitle) ? "ไม่ระบุชื่อตอน" : chapterTitle.Trim())}]");
        sb.AppendLine(contentText.Trim());
        sb.AppendLine();
        sb.Append($"กรุณาสรุปเนื้อหาตอนนี้เป็นภาษาไทยตามรูปแบบ ({GetStyleLabel(style)}) ด้านบน:");
        return sb.ToString();
    }

    public static string BuildMapUserPrompt(
        string chapterTitle,
        string chunkText,
        int partIndex,
        int totalParts,
        IReadOnlyList<GlossaryEntry> relevantGlossary,
        IReadOnlyList<Chapter> previousSummaries)
    {
        var sb = new StringBuilder(chunkText.Length + 1024);
        if (partIndex == 1)
        {
            AppendContextSections(sb, relevantGlossary, previousSummaries);
        }
        else
        {
            AppendGlossarySection(sb, relevantGlossary);
        }

        sb.AppendLine($"[ตอน: {(string.IsNullOrWhiteSpace(chapterTitle) ? "ไม่ระบุชื่อตอน" : chapterTitle.Trim())} — ช่วงที่ {partIndex}/{totalParts}]");
        sb.AppendLine(chunkText.Trim());
        sb.AppendLine();
        sb.Append("กรุณาสกัดเหตุการณ์สำคัญ รายละเอียดตัวละคร และปมสำคัญของช่วงนี้เป็นภาษาไทยแบบกระชับเรียงตามลำดับ (ใช้ Bullet):");
        return sb.ToString();
    }

    public static string BuildReduceUserPrompt(
        string chapterTitle,
        IReadOnlyList<string> partSummaries,
        IReadOnlyList<GlossaryEntry> relevantGlossary,
        IReadOnlyList<Chapter> previousSummaries,
        SummaryStyle style)
    {
        var sb = new StringBuilder(2048);
        AppendContextSections(sb, relevantGlossary, previousSummaries);

        sb.AppendLine($"[สรุปย่อยของตอน: {(string.IsNullOrWhiteSpace(chapterTitle) ? "ไม่ระบุชื่อตอน" : chapterTitle.Trim())}]");
        for (int i = 0; i < partSummaries.Count; i++)
        {
            sb.AppendLine($"--- ช่วงที่ {i + 1}/{partSummaries.Count} ---");
            sb.AppendLine(partSummaries[i].Trim());
            sb.AppendLine();
        }

        sb.Append($"กรุณาเรียบเรียงและรวมสรุปย่อยทุกช่วงให้เป็นบทสรุปเดียวที่ต่อเนื่องสมบูรณ์ ไม่ซ้ำซ้อน ตามรูปแบบ ({GetStyleLabel(style)}):");
        return sb.ToString();
    }

    private static string GetStyleLabel(SummaryStyle style) => style switch
    {
        SummaryStyle.ConciseBullet => "กระชับ Bullet",
        SummaryStyle.Narrative => "เล่าเรื่องย่อ",
        SummaryStyle.Detailed => "ละเอียด",
        _ => "กระชับ Bullet"
    };

    private static void AppendContextSections(
        StringBuilder sb,
        IReadOnlyList<GlossaryEntry> relevantGlossary,
        IReadOnlyList<Chapter> previousSummaries)
    {
        AppendGlossarySection(sb, relevantGlossary);

        if (previousSummaries.Count > 0)
        {
            sb.AppendLine("[บริบทบทสรุปตอนก่อนหน้า (ใช้อ้างอิงความต่อเนื่องเท่านั้น ไม่ต้องสรุปซ้ำ)]");
            foreach (var prev in previousSummaries)
            {
                if (string.IsNullOrWhiteSpace(prev.SummaryText)) continue;
                string title = string.IsNullOrWhiteSpace(prev.Title) ? $"ตอนที่ {prev.Ordinal}" : prev.Title.Trim();
                sb.AppendLine($"• {title}: {TruncateContext(prev.SummaryText, MaxPreviousSummaryContextChars)}");
            }
            sb.AppendLine();
        }
    }

    private static void AppendGlossarySection(StringBuilder sb, IReadOnlyList<GlossaryEntry> relevantGlossary)
    {
        if (relevantGlossary.Count == 0) return;

        sb.AppendLine("[พจนานุกรมชื่อเฉพาะ (Glossary)]");
        foreach (var entry in relevantGlossary)
        {
            string notePart = string.IsNullOrWhiteSpace(entry.Notes) ? string.Empty : $" ({entry.Notes.Trim()})";
            sb.AppendLine($"- {entry.SourceTerm} = {entry.TargetTerm}{notePart}");
        }
        sb.AppendLine();
    }

    private static string TruncateContext(string text, int maxChars)
    {
        string compact = text.Replace("\r\n", " ").Replace('\n', ' ').Trim();
        if (compact.Length <= maxChars) return compact;
        return compact.Substring(0, maxChars).TrimEnd() + "...";
    }
}
