namespace ISTDocAi.Infrastructure.Configuration.DocAi;

public sealed class RetentionOptions
{
    // The daily job. Keep it on: it also returns stuck reserved pages to the customers' balances.
    public bool Enabled { get; set; } = true;
    // Off by decision (December 2026): results, submissions and file names older than 13 months are kept.
    public bool DeleteOldResults { get; set; }
    public TimeSpan RunAtUtc { get; set; } = TimeSpan.FromHours(2);
}
