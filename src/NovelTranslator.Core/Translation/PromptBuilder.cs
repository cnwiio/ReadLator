using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using NovelTranslator.Core.Llm;
using NovelTranslator.Core.Models;
using NovelTranslator.Core.Settings;

namespace NovelTranslator.Core.Translation;

public class PromptBuilder
{
    public const string DefaultSystemPromptTemplate = @"คุณคือนักแปลนิยายมืออาชีพ แปลจาก {SourceLang} เป็น {TargetLang}

หลักการแปลนิยายคุณภาพสูง:
1. แปลให้ครบถ้วนทุกประโยค ไม่ตัดทอน ไม่สรุป และไม่แต่งเนื้อหาเพิ่มเอง
2. รักษาโครงสร้างย่อหน้าและบทสนทนาให้ตรงกับต้นฉบับ
3. ภาษาปลายทาง ({TargetLang}) ต้องลื่นไหลเป็นธรรมชาติแบบวรรณกรรม ไม่แปลตรงตัวทื่อๆ (Anti-Translationese):
   - หลีกเลี่ยง Passive Voice แข็งๆ เช่น 'ถูกทำให้...' หรือ 'ได้รับการ...' ให้ปรับเป็นประโยคที่เจ้าของภาษาพูดจริง
   - ละประธานที่ซ้ำซ้อนในย่อหน้าเดียวกัน (ไม่จำเป็นต้องใส่สรรพนามซ้ำทุกประโยคเหมือนต้นฉบับ)
   - ปรับสำนวนบทสนทนาให้มีชีวิตชีวาตามบุคลิกและอารมณ์ของตัวละคร
4. รักษามุมมองการเล่า (Point of View - POV) ให้เคร่งครัดและต่อเนื่องตลอดทั้งเรื่อง:
   - หากเนื้อเรื่องเล่าแบบบุรุษที่ 1 (ตัวเอกเล่าเหตุการณ์ผ่านสายตา/ความคิดตัวเอง เช่น I walked...) ให้ใช้สรรพนามและน้ำเสียงของตัวเอกเสมอ ห้ามหลุดไปเล่าแบบบุคคลที่สาม
   - หากเล่าแบบบุรุษที่ 3 (ผู้บรรยายบุคคลภายนอก เช่น He/She walked...) ให้คุมระยะห่างและสรรพนามให้ถูกต้อง
5. ใช้คำศัพท์ตาม glossary อย่างเคร่งครัด
6. ตอบเฉพาะคำแปลเท่านั้น ห้ามใส่คำเกริ่น สรุป หรือคำอธิบายใดๆ ทั้งสิ้น
{StyleNotes}";

    public const string DefaultPolishSystemPromptTemplate = @"คุณคือบรรณาธิการและนักเกลาสำนวนนิยายมืออาชีพ (ภาษาเป้าหมาย: {TargetLang})
หน้าที่ของคุณคืออ่านทวนคำแปลร่างแรกเทียบกับต้นฉบับ ({SourceLang}) แล้วเกลาสำนวนให้สละสลวย ลื่นไหลเป็นธรรมชาติยิ่งขึ้น

หลักการเกลาคำคุณภาพสูง:
1. ปรับภาษาให้เป็นธรรมชาติแบบวรรณกรรม ขจัดกลิ่นอายคำแปลตรงตัว (Anti-Translationese) ลดคำซ้ำ ประธานฟุ่มเฟือย และโครงสร้างประโยคแข็งๆ
2. รักษาความหมายและรายละเอียดจากต้นฉบับให้ครบถ้วนทุกประโยค ห้ามตัดทอน สรุป หรือแต่งเนื้อหาเพิ่มเอง
3. รักษาโครงสร้างย่อหน้า บทสนทนา จังหวะการเล่า และมุมมองการเล่า (POV) ให้ตรงกับต้นฉบับและต่อเนื่องกับบริบทก่อนหน้า
4. คงคำศัพท์เฉพาะ ชื่อตัวละคร และสถานที่ตาม Glossary อย่างเคร่งครัด ห้ามเปลี่ยนคำที่กำหนดไว้ใน Glossary
5. ตอบเฉพาะเนื้อหาฉบับเกลาคำแล้วเท่านั้น ห้ามใส่คำเกริ่น หมายเหตุ คำอธิบาย หรือเปรียบเทียบก่อน-หลังใดๆ ทั้งสิ้น
{StyleNotes}";

    public static bool IsFullPromptTemplate(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return false;
        string trimmed = prompt.Trim();
        return trimmed.Contains('\n')
            || trimmed.Contains("{SourceLang}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("{TargetLang}", StringComparison.OrdinalIgnoreCase)
            || trimmed.Contains("{StyleNotes}", StringComparison.OrdinalIgnoreCase);
    }

    public static string ApplyPromptTemplate(string template, Story story)
    {
        string targetLang = string.IsNullOrWhiteSpace(story.TargetLang) ? "Thai" : story.TargetLang;
        string result = template
            .Replace("{SourceLang}", story.SourceLang ?? string.Empty, StringComparison.OrdinalIgnoreCase)
            .Replace("{TargetLang}", targetLang, StringComparison.OrdinalIgnoreCase);

        string styleText = string.IsNullOrWhiteSpace(story.StyleNotes)
            ? string.Empty
            : $"คำแนะนำสไตล์และโทนเรื่อง: {story.StyleNotes}";

        if (result.Contains("{StyleNotes}", StringComparison.OrdinalIgnoreCase))
        {
            result = result.Replace("{StyleNotes}", styleText, StringComparison.OrdinalIgnoreCase);
        }
        else if (!string.IsNullOrEmpty(styleText))
        {
            result = $"{result.TrimEnd()}\n{styleText}";
        }

        return result.Trim();
    }

    private static string BuildPromptFromTemplate(string defaultTemplate, Story story, string? customSystemPrompt)
    {
        if (string.IsNullOrWhiteSpace(customSystemPrompt))
        {
            return ApplyPromptTemplate(defaultTemplate, story);
        }

        if (IsFullPromptTemplate(customSystemPrompt))
        {
            return ApplyPromptTemplate(customSystemPrompt.Trim(), story);
        }

        return $"{ApplyPromptTemplate(defaultTemplate, story)}\nคำสั่งพิเศษจากผู้ใช้: {customSystemPrompt.Trim()}";
    }

    public static string BuildSystemPrompt(Story story, string? customSystemPrompt = null)
        => BuildPromptFromTemplate(DefaultSystemPromptTemplate, story, customSystemPrompt);

    public static string BuildPolishSystemPrompt(Story story, string? customSystemPrompt = null)
        => BuildPromptFromTemplate(DefaultPolishSystemPromptTemplate, story, customSystemPrompt);

    public static string ResolvePovHint(string text, PovDetectionMode povMode = PovDetectionMode.Auto)
    {
        return povMode switch
        {
            PovDetectionMode.Off => string.Empty,
            PovDetectionMode.FirstPerson => "มุมมองการเล่าของส่วนนี้: บุรุษที่ 1 (เล่าผ่านมุมมอง/สายตา/ความคิดของตัวเอกโดยตรง ใช้สรรพนามแทนตัวเอกให้เหมาะสมต่อเนื่อง)",
            PovDetectionMode.ThirdPerson => "มุมมองการเล่าของส่วนนี้: บุรุษที่ 3 (ผู้บรรยายเล่าเหตุการณ์บุคคลที่สาม คุมสรรพนามและชื่อตัวละครให้สม่ำเสมอ)",
            _ => DetectPovHint(text)
        };
    }

    private static readonly Regex QuotedDialogueRegex = new(@"[""“][^""”\r\n]*[""”]|「[^」\r\n]*」|『[^』\r\n]*』", RegexOptions.Compiled);
    private static readonly Regex FirstPersonPronounRegex = new(@"\b(I'm|I've|I'll|I'd|myself|mine|me|my|I)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex ThirdPersonPronounRegex = new(@"\b(he|him|his|she|her|hers|they|them|their)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CjkFirstPersonRegex = new(@"我|私|俺|僕|わたし|ぼく|おれ|나는|내가|저는|제가|나의", RegexOptions.Compiled);
    private static readonly Regex CjkThirdPersonRegex = new(@"他|她|彼|彼女|그녀|그는|그가|그들", RegexOptions.Compiled);

    /// <summary>
    /// สแกนมุมมองการเล่าเรื่อง (POV) จากเนื้อหานอกเครื่องหมายคำพูด (รองรับทั้งอังกฤษและ CJK/เกาหลี)
    /// </summary>
    public static string DetectPovHint(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        // ลบข้อความในเครื่องหมายคำพูด (เฉพาะภายในบรรทัดเดียวกันเพื่อไม่ให้ quote ที่ไม่ปิดกลืนทั้งตอน)
        string narrationOnly = QuotedDialogueRegex.Replace(text, " ");

        int firstCount = FirstPersonPronounRegex.Count(narrationOnly) + CjkFirstPersonRegex.Count(narrationOnly);
        int thirdCount = ThirdPersonPronounRegex.Count(narrationOnly) + CjkThirdPersonRegex.Count(narrationOnly);

        if (firstCount >= 3 && firstCount * 1.5 >= thirdCount)
        {
            return "มุมมองการเล่าของส่วนนี้: บุรุษที่ 1 (เล่าผ่านมุมมอง/สายตา/ความคิดของตัวเอกโดยตรง ใช้สรรพนามแทนตัวเอกให้เหมาะสมต่อเนื่อง)";
        }
        else if (thirdCount >= 3)
        {
            return "มุมมองการเล่าของส่วนนี้: บุรุษที่ 3 (ผู้บรรยายเล่าเหตุการณ์บุคคลที่สาม คุมสรรพนามและชื่อตัวละครให้สม่ำเสมอ)";
        }

        return string.Empty;
    }

    public static List<ChatMessage> BuildMessages(
        Story story,
        string chunkText,
        IEnumerable<GlossaryEntry> matchedGlossary,
        string? previousSourceContext = null,
        string? previousTranslationContext = null,
        string? retryHint = null,
        string? customSystemPrompt = null,
        string? nextSourceContext = null,
        PovDetectionMode povMode = PovDetectionMode.Auto,
        string? precomputedPovHint = null)
    {
        var messages = new List<ChatMessage>
        {
            new ChatMessage { Role = "system", Content = BuildSystemPrompt(story, customSystemPrompt) }
        };

        var userSb = new StringBuilder();
        AppendPovAndGlossary(userSb, chunkText, matchedGlossary, povMode, precomputedPovHint);

        // 3. บริบทย่อหน้าก่อนหน้า (ถ้ามี)
        if (!string.IsNullOrWhiteSpace(previousSourceContext))
        {
            userSb.AppendLine("### บริบทย่อหน้าก่อนหน้า (ห้ามแปลซ้ำ ใช้อ้างอิงความต่อเนื่องของสำนวนและสรรพนามเท่านั้น):");
            userSb.AppendLine("[ต้นฉบับก่อนหน้า]");
            userSb.AppendLine(previousSourceContext.Trim());
            if (!string.IsNullOrWhiteSpace(previousTranslationContext))
            {
                userSb.AppendLine("[คำแปลก่อนหน้า]");
                userSb.AppendLine(previousTranslationContext.Trim());
            }
            userSb.AppendLine();
        }

        // 4. บริบทย่อหน้าถัดไป (Look-Ahead Context ถ้ามี)
        if (!string.IsNullOrWhiteSpace(nextSourceContext))
        {
            userSb.AppendLine("### บริบทย่อหน้าถัดไป (ห้ามแปล ใช้อ้างอิงผู้พูดและเหตุการณ์ที่กำลังจะเกิดขึ้นเพื่อเลือกคำแปลให้เข้ากัน):");
            userSb.AppendLine(nextSourceContext.Trim());
            userSb.AppendLine();
        }

        // 5. เนื้อหาที่ต้องแปล (มาก่อน retryHint เพื่อให้ KV-Cache ของ prefix คงอยู่ตอน Retry)
        userSb.AppendLine("### ข้อความที่ต้องแปล:");
        userSb.AppendLine(chunkText.Trim());

        // 6. ข้อความเตือนแก้ไขถ้าเป็นการลองแปลใหม่ (วางท้ายสุดหลัง chunkText)
        if (!string.IsNullOrWhiteSpace(retryHint))
        {
            userSb.AppendLine();
            userSb.AppendLine("### ข้อผิดพลาดจากการแปลรอบก่อนที่ต้องแก้ไข:");
            userSb.AppendLine(retryHint.Trim());
        }

        messages.Add(new ChatMessage { Role = "user", Content = userSb.ToString() });
        return messages;
    }

    public static List<ChatMessage> BuildPolishMessages(
        Story story,
        string chunkText,
        string draftTranslation,
        IEnumerable<GlossaryEntry> matchedGlossary,
        string? previousTranslationContext = null,
        string? customSystemPrompt = null,
        PovDetectionMode povMode = PovDetectionMode.Auto,
        string? precomputedPovHint = null)
    {
        var messages = new List<ChatMessage>
        {
            new ChatMessage { Role = "system", Content = BuildPolishSystemPrompt(story, customSystemPrompt) }
        };

        var userSb = new StringBuilder();
        AppendPovAndGlossary(userSb, chunkText, matchedGlossary, povMode, precomputedPovHint);

        if (!string.IsNullOrWhiteSpace(previousTranslationContext))
        {
            userSb.AppendLine("### บริบทคำแปลก่อนหน้า (ห้ามแปลซ้ำ ใช้อ้างอิงความต่อเนื่องของสำนวนเท่านั้น):");
            userSb.AppendLine(previousTranslationContext.Trim());
            userSb.AppendLine();
        }

        userSb.AppendLine("### ข้อความต้นฉบับ (ใช้อ้างอิงความถูกต้องครบถ้วน):");
        userSb.AppendLine(chunkText.Trim());
        userSb.AppendLine();

        userSb.AppendLine("### คำแปลร่างแรกที่ต้องเกลาสำนวนให้ดีขึ้น:");
        userSb.AppendLine(draftTranslation.Trim());

        messages.Add(new ChatMessage { Role = "user", Content = userSb.ToString() });
        return messages;
    }

    private static void AppendPovAndGlossary(
        StringBuilder userSb,
        string chunkText,
        IEnumerable<GlossaryEntry> matchedGlossary,
        PovDetectionMode povMode,
        string? precomputedPovHint)
    {
        // 1. POV Hint ก่อน Glossary เพื่อความคงที่ของ prefix ใน KV-Cache (#28)
        string povHint = precomputedPovHint ?? ResolvePovHint(chunkText, povMode);
        if (!string.IsNullOrWhiteSpace(povHint))
        {
            userSb.AppendLine("### คำแนะนำมุมมองการเล่าเรื่อง (POV):");
            userSb.AppendLine($"- {povHint}");
            userSb.AppendLine();
        }

        // 2. Glossary ที่เกี่ยวข้อง
        var glossaryList = matchedGlossary as IReadOnlyList<GlossaryEntry> ?? matchedGlossary.ToList();
        if (glossaryList.Count > 0)
        {
            userSb.AppendLine("### Glossary (บังคับใช้ตามนี้):");
            foreach (var g in glossaryList)
            {
                string note = string.IsNullOrWhiteSpace(g.Notes) ? "" : $" ({g.Notes})";
                userSb.AppendLine($"- {g.SourceTerm} => {g.TargetTerm}{note}");
            }
            userSb.AppendLine();
        }
    }
}
