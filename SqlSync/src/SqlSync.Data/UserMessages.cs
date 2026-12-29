using Dapper;
using Microsoft.Data.SqlClient;

namespace SqlSync.Data;

// A custom error message (sp_addmessage) in one language.
public record UserMessage(int MessageId, int LanguageId, int Severity, bool IsLogged, string Text, string Language)
{
    public const int English = 1033;
}

public static class UserMessages
{
    // English comes first, because the other languages of a message can only be added after it.
    public static async Task<List<UserMessage>> ReadAsync(SqlConnection conn) =>
        (await conn.QueryAsync<UserMessage>($@"
            SELECT m.message_id AS MessageId, CAST(m.language_id AS INT) AS LanguageId, CAST(m.severity AS INT) AS Severity,
                   m.is_event_logged AS IsLogged, m.text AS Text, l.name AS Language
            FROM sys.messages m
            CROSS APPLY (SELECT TOP 1 name FROM sys.syslanguages WHERE msglangid = m.language_id ORDER BY langid) l
            WHERE m.message_id > 50000
            ORDER BY m.message_id, CASE WHEN m.language_id = {UserMessage.English} THEN 0 ELSE 1 END, m.language_id")).ToList();

    public static List<ObjectComparison<UserMessage>> Compare(List<UserMessage> primary, List<UserMessage> secondary)
    {
        var existing = secondary.ToDictionary(m => (m.MessageId, m.LanguageId));
        return primary.Select(p =>
        {
            if (!existing.TryGetValue((p.MessageId, p.LanguageId), out var s))
                return new ObjectComparison<UserMessage>(p, "Missing", $"{p.Language}: {p.Text}");

            var diffs = new List<string>();
            if (p.Text != s.Text) diffs.Add("text");
            if (p.Severity != s.Severity) diffs.Add("severity");
            if (p.IsLogged != s.IsLogged) diffs.Add("event log setting");
            return new ObjectComparison<UserMessage>(p, diffs.Count == 0 ? "InSync" : "Differs",
                p.Language + (diffs.Count == 0 ? "" : $": different {string.Join(", ", diffs)}"));
        }).ToList();
    }
}
