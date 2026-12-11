using System;

namespace FactoryCentral.Domain.System;

public class AdminUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Username { get; set; } = "local-admin";
    public string PasswordHash { get; set; } = string.Empty;
    public long CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    public long? LastLoginAtUtc { get; set; }
}

public class AppSetting
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
    public long UpdatedAtUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}

public class ActivityLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? WorkerId { get; set; }
    public Guid? ExecutionId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public long TimestampUtc { get; set; } = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
}
