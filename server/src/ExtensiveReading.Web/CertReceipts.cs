using ExtensiveReading.Core;
using ExtensiveReading.Data;

namespace ExtensiveReading.Web;

/// <summary>Saves a photo posted in the group as a certification and answers it, so the sender knows which day it counted for.</summary>
public sealed class CertReceipts(ClubStore store, TelegramClient telegram, TimeProvider clock, ILogger<CertReceipts> log)
{
    public async Task HandleAsync(PhotoMessage message, CancellationToken ct)
    {
        // Anonymous admins and channels post through a bot account, so there is nobody to credit.
        if (message.Photo is not { Count: > 0 } photo || message.From is not { IsBot: false } from) return;

        var at = DateTimeOffset.FromUnixTimeSeconds(message.Date);
        var user = from.Id.ToString();
        var isNew = await store.SaveCertificationAsync(
            new PostedPhoto(user, from.FirstName, from.LastName, from.Username, message.MessageId, message.AlbumId, photo[^1].FileId, message.Caption ?? "", at),
            clock.GetUtcNow(), ct);
        if (!isNew) return; // Another photo of the same album, or Telegram sending the same message again.

        var week = CertWeek.At(at);
        var mine = (await store.ListCertificationsAsync(week, week, ct)).Where(e => e.UserId == user).ToList();
        var day = CertCalendar.DayOf(at);
        var text = Text(at, mine.Count(e => CertCalendar.DayOf(e.At) == day) > 1, Certifications.CountByUser(mine, week)[user], (await store.GetFinePoliciesAsync(ct)).For(week).Target);
        try
        {
            await telegram.ReplyInGroupAsync(message.MessageId, text, ct);
        }
        catch (HttpRequestException e)
        {
            log.LogWarning("Could not answer a certification: {Status}", e.StatusCode?.ToString() ?? "refused by Telegram");
        }
    }

    public static string Text(DateTimeOffset at, bool already, int count, int target)
    {
        var day = CertCalendar.DayOf(at);
        var date = $"{day.Month}월 {day.Day}일({"일월화수목금토"[(int)day.DayOfWeek]})";
        var text = (already ? $"✅ {date}은 이미 인증됐어요." : $"✅ {date} 인증 완료!") + $"\n이번 주 {count}/{target}회" + (count >= target ? " · 목표 달성 🎉" : "");
        return DateOnly.FromDateTime(CertCalendar.ToKst(at)) == day ? text : text + "\n새벽 2시까지 올린 사진은 전날 인증으로 세요.";
    }
}
