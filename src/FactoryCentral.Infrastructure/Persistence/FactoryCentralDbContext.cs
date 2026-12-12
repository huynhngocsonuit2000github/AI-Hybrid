using FactoryCentral.Domain.AiAccounts;
using FactoryCentral.Domain.ControlCenter;
using FactoryCentral.Domain.Execution;
using FactoryCentral.Domain.Requirements;
using FactoryCentral.Domain.System;
using FactoryCentral.Domain.Workers;
using Microsoft.EntityFrameworkCore;

namespace FactoryCentral.Infrastructure.Persistence;

public class FactoryCentralDbContext : DbContext
{
    public FactoryCentralDbContext(DbContextOptions<FactoryCentralDbContext> options) : base(options)
    {
    }

    // Workers & Templates
    public DbSet<Worker> Workers => Set<Worker>();
    public DbSet<WorkerTemplate> WorkerTemplates => Set<WorkerTemplate>();
    public DbSet<WorkerOperation> WorkerOperations => Set<WorkerOperation>();
    public DbSet<WorkerClaim> WorkerClaims => Set<WorkerClaim>();

    // AI Accounts & Quota Telemetry
    public DbSet<AiAccount> AiAccounts => Set<AiAccount>();
    public DbSet<AiAccountWorkerLink> AiAccountWorkerLinks => Set<AiAccountWorkerLink>();
    public DbSet<AiQuotaSnapshot> AiQuotaSnapshots => Set<AiQuotaSnapshot>();
    public DbSet<AiUsageLedgerEntry> AiUsageLedger => Set<AiUsageLedgerEntry>();

    // Control Center: Projects & Worker Pool
    public DbSet<ProjectConfig> Projects => Set<ProjectConfig>();
    public DbSet<WorkerPoolEntry> WorkerPool => Set<WorkerPoolEntry>();
    public DbSet<ProjectWorkerAssignment> ProjectWorkerAssignments => Set<ProjectWorkerAssignment>();

    // Execution Queue, Tasks, GitHub Delivery & Dependencies
    public DbSet<GitHubCredential> GitHubCredentials => Set<GitHubCredential>();
    public DbSet<JiraTask> JiraTasks => Set<JiraTask>();
    public DbSet<IntakeLog> IntakeLogs => Set<IntakeLog>();
    public DbSet<TaskExecution> TaskExecutions => Set<TaskExecution>();
    public DbSet<AgentRunRecord> AgentRuns => Set<AgentRunRecord>();
    public DbSet<TaskDelivery> TaskDeliveries => Set<TaskDelivery>();
    public DbSet<PrReview> PrReviews => Set<PrReview>();
    public DbSet<PrConflict> PrConflicts => Set<PrConflict>();
    public DbSet<ExecutionChangeSummary> ExecutionChangeSummaries => Set<ExecutionChangeSummary>();
    public DbSet<TaskDependencyEdge> TaskDependencies => Set<TaskDependencyEdge>();
    public DbSet<JiraDependencyState> JiraDependencyStates => Set<JiraDependencyState>();
    public DbSet<MergeReservation> MergeReservations => Set<MergeReservation>();

    // Requirement Sync & Jira Mapping
    public DbSet<RequirementSourceConfig> RequirementSources => Set<RequirementSourceConfig>();
    public DbSet<IncomingRequirement> IncomingRequirements => Set<IncomingRequirement>();
    public DbSet<RequirementJiraMapping> RequirementJiraMappings => Set<RequirementJiraMapping>();
    public DbSet<RequirementJiraTicket> RequirementJiraTickets => Set<RequirementJiraTicket>();
    public DbSet<RequirementSyncEvent> RequirementSyncEvents => Set<RequirementSyncEvent>();

    // System
    public DbSet<AdminUser> Admins => Set<AdminUser>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<ActivityLog> Activity => Set<ActivityLog>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Workers & Templates
        modelBuilder.Entity<Worker>(entity =>
        {
            entity.ToTable("Workers");
            entity.HasKey(w => w.Id);
            entity.Property(w => w.DisplayName).HasMaxLength(80).IsRequired();
            entity.Property(w => w.Provider).HasMaxLength(40).IsRequired();
            entity.Property(w => w.RuntimeState).HasConversion<string>().IsRequired();
            entity.Property(w => w.AuthState).HasConversion<string>().IsRequired();
            entity.Property(w => w.DesiredRuntime).HasConversion<string>().IsRequired();
            entity.Property(w => w.TemplateName).HasMaxLength(80);
            entity.Property(w => w.LinuxUser).HasMaxLength(64).HasDefaultValue("worker").IsRequired();
            entity.Property(w => w.Shell).HasMaxLength(64).HasDefaultValue("/bin/bash").IsRequired();
            entity.Property(w => w.RestartPolicy).HasMaxLength(32).HasDefaultValue("unless-stopped").IsRequired();
            entity.Property(w => w.EnvironmentJson).HasDefaultValue("{}").IsRequired();
            entity.Property(w => w.SecretRefsJson).HasDefaultValue("[]").IsRequired();
            entity.Property(w => w.NetworkMode).HasMaxLength(120);
            entity.Property(w => w.NetworkAlias).HasMaxLength(120);
            entity.Property(w => w.SshUsername).HasMaxLength(64).HasDefaultValue("worker").IsRequired();
            entity.Property(w => w.SshInternalPort).HasDefaultValue(2222);
            entity.Property(w => w.SshBindHost).HasMaxLength(64);
            entity.Property(w => w.SshHostFingerprint).HasMaxLength(200);
            entity.Property(w => w.SshAuthorizedKeysJson).HasDefaultValue("[]").IsRequired();
            entity.HasIndex(w => w.IsDeleted);
            entity.HasIndex(w => w.TemplateId);
            entity.HasIndex(w => w.SshHostPort)
                .IsUnique()
                .HasDatabaseName("UX_Workers_SshHostPort")
                .HasFilter("\"IsDeleted\" = 0 AND \"SshHostPort\" IS NOT NULL");
        });

        modelBuilder.Entity<WorkerTemplate>(entity =>
        {
            entity.ToTable("WorkerTemplates");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Name).HasMaxLength(80).IsRequired();
            entity.Property(t => t.Description).HasMaxLength(500);
            entity.Property(t => t.Architecture).HasMaxLength(32).IsRequired();
            entity.Property(t => t.Provider).HasMaxLength(40).IsRequired();
            entity.Property(t => t.BaseImage).HasMaxLength(200).IsRequired();
            entity.Property(t => t.PackagesJson).HasMaxLength(2000).IsRequired();
            entity.Property(t => t.LinuxUser).HasMaxLength(64).IsRequired();
            entity.Property(t => t.Shell).HasMaxLength(64).IsRequired();
            entity.Property(t => t.RestartPolicy).HasMaxLength(32).IsRequired();
            entity.Property(t => t.HealthProbeCommand).HasMaxLength(250).IsRequired();
            entity.Property(t => t.WorkspacePath).HasMaxLength(250).IsRequired();
            entity.Property(t => t.AuthStrategy).HasMaxLength(64).IsRequired();
            entity.Property(t => t.CacheStrategy).HasMaxLength(64);
            entity.Property(t => t.DefaultEnvJson).IsRequired();
            entity.Property(t => t.SecretRefsJson).IsRequired();
            entity.Property(t => t.SshUsername).HasMaxLength(64).IsRequired();
            entity.Property(t => t.NetworkName).HasMaxLength(80).IsRequired();
            entity.Property(t => t.SshPublicKeysJson).IsRequired();
            entity.HasIndex(t => t.Name)
                .IsUnique()
                .HasDatabaseName("UX_WorkerTemplates_Name")
                .HasFilter("\"IsArchived\" = 0");
        });

        modelBuilder.Entity<WorkerOperation>(entity =>
        {
            entity.ToTable("WorkerOperations");
            entity.HasKey(o => o.Id);
            entity.Property(o => o.InstallationId).HasMaxLength(64).IsRequired();
            entity.Property(o => o.Action).HasMaxLength(64).IsRequired();
            entity.Property(o => o.IdempotencyKey).HasMaxLength(128).IsRequired();
            entity.Property(o => o.State).HasMaxLength(32).IsRequired();
            entity.HasIndex(o => new { o.InstallationId, o.Action, o.IdempotencyKey })
                .IsUnique()
                .HasDatabaseName("UX_WorkerOperations_Idempotency");
        });

        modelBuilder.Entity<WorkerClaim>(entity =>
        {
            entity.ToTable("WorkerClaims");
            entity.HasKey(c => c.WorkerId);
            entity.Property(c => c.OwnerKind).HasMaxLength(64).IsRequired();
        });

        // AI Accounts & Quota
        modelBuilder.Entity<AiAccount>(entity =>
        {
            entity.ToTable("AiAccounts");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(a => a.Provider).HasMaxLength(40).IsRequired();
            entity.Property(a => a.SubscriptionType).HasMaxLength(100);
            entity.Property(a => a.AccountEmail).HasMaxLength(254);
            entity.Property(a => a.AuthStatus).HasMaxLength(40).IsRequired();
            entity.HasIndex(a => a.DisplayName).IsUnique();
        });

        modelBuilder.Entity<AiAccountWorkerLink>(entity =>
        {
            entity.ToTable("AiAccountWorkerLinks");
            entity.HasKey(l => new { l.AccountId, l.WorkerId });
        });

        modelBuilder.Entity<AiQuotaSnapshot>(entity =>
        {
            entity.ToTable("AiQuotaSnapshots");
            entity.HasKey(q => q.Id);
            entity.Property(q => q.DataSource).HasConversion<string>().IsRequired();
            entity.Property(q => q.RateLimitStatus).HasConversion<string>().IsRequired();
            entity.HasIndex(q => new { q.AccountId, q.CapturedAtUtc });
            entity.HasIndex(q => new { q.WorkerId, q.CapturedAtUtc });
        });

        modelBuilder.Entity<AiUsageLedgerEntry>(entity =>
        {
            entity.ToTable("AiUsageLedger");
            entity.HasKey(u => u.Id);
            entity.Property(u => u.DataSource).HasConversion<string>().IsRequired();
            entity.HasIndex(u => new { u.AccountId, u.RecordedAtUtc });
            entity.HasIndex(u => new { u.WorkerId, u.RecordedAtUtc });
        });

        // Control Center: Projects & Worker Pool
        modelBuilder.Entity<ProjectConfig>(entity =>
        {
            entity.ToTable("Projects");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Name).HasMaxLength(80).IsRequired();
            entity.Property(p => p.GitHubUrl).HasMaxLength(500).IsRequired();
            entity.Property(p => p.DefaultBranch).HasMaxLength(160).IsRequired();
            entity.Property(p => p.JiraProjectKey).HasMaxLength(64).IsRequired();
            entity.Property(p => p.AccessMode).HasMaxLength(40).IsRequired();
            entity.Property(p => p.WorkspaceStrategy).HasMaxLength(40).IsRequired();
            entity.HasIndex(p => p.Name).IsUnique();
            entity.HasIndex(p => p.JiraProjectKey).IsUnique();
        });

        modelBuilder.Entity<WorkerPoolEntry>(entity =>
        {
            entity.ToTable("WorkerPool");
            entity.HasKey(p => p.WorkerId);
            entity.Property(p => p.DisplayName).HasMaxLength(120).IsRequired();
            entity.Property(p => p.Host).HasMaxLength(256).IsRequired();
            entity.Property(p => p.Username).HasMaxLength(64).IsRequired();
            entity.Property(p => p.WorkspaceRoot).HasMaxLength(1024).IsRequired();
            entity.Property(p => p.HostFingerprint).HasMaxLength(200).IsRequired();
            entity.Property(p => p.SshStatus).HasMaxLength(40).IsRequired();
        });

        modelBuilder.Entity<ProjectWorkerAssignment>(entity =>
        {
            entity.ToTable("ProjectWorkerAssignments");
            entity.HasKey(a => new { a.ProjectId, a.WorkerId });
        });

        // Execution & Compatibility
        modelBuilder.Entity<GitHubCredential>(entity =>
        {
            entity.ToTable("GitHubCredentials");
            entity.HasKey(c => c.Id);
            entity.Property(c => c.Name).HasMaxLength(100).IsRequired();
            entity.Property(c => c.Username).HasMaxLength(100).IsRequired();
            entity.HasIndex(c => c.Name).IsUnique();
        });

        modelBuilder.Entity<JiraTask>(entity =>
        {
            entity.ToTable("JiraTasks");
            entity.HasKey(t => t.Id);
            entity.Property(t => t.Id).HasMaxLength(64);
            entity.Property(t => t.IssueKey).HasMaxLength(128).IsRequired();
            entity.HasIndex(t => new { t.JiraSite, t.IssueId }).IsUnique();
            entity.HasIndex(t => t.IssueKey);
            entity.HasIndex(t => new { t.ReceivedAt, t.Id });
        });

        modelBuilder.Entity<IntakeLog>(entity =>
        {
            entity.ToTable("IntakeLogs");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).ValueGeneratedOnAdd();
            entity.HasIndex(l => l.CorrelationId).IsUnique();
            entity.HasIndex(l => l.Timestamp);
        });

        modelBuilder.Entity<TaskExecution>(entity =>
        {
            entity.ToTable("TaskExecutions");
            entity.HasKey(e => e.ExecutionId);
            entity.Property(e => e.ExecutionId).HasMaxLength(64);
            entity.HasIndex(e => new { e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.TaskId, e.CreatedAt });
            entity.HasIndex(e => e.TaskId)
                .IsUnique()
                .HasDatabaseName("UX_TaskExecutions_ActiveTicket")
                .HasFilter("\"Status\" IN ('Queued', 'Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");
            entity.HasIndex(e => new { e.RepositoryId, e.PrNumber })
                .IsUnique()
                .HasDatabaseName("UX_TaskExecutions_ActivePr")
                .HasFilter("\"PrNumber\" IS NOT NULL AND \"Status\" IN ('Queued', 'Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");
            entity.HasIndex(e => e.WorkerId)
                .IsUnique()
                .HasDatabaseName("UX_TaskExecutions_ActiveWorker")
                .HasFilter("\"WorkerId\" IS NOT NULL AND \"Status\" IN ('Preparing', 'Coding', 'Verifying', 'Delivering', 'Recovery Required')");
            entity.HasIndex(e => e.JobIdentity)
                .IsUnique()
                .HasDatabaseName("UX_TaskExecutions_JobIdentity")
                .HasFilter("\"JobIdentity\" IS NOT NULL");
        });

        modelBuilder.Entity<AgentRunRecord>(entity =>
        {
            entity.ToTable("AgentRuns");
            entity.HasKey(r => r.RunId);
        });

        modelBuilder.Entity<TaskDelivery>(entity =>
        {
            entity.ToTable("TaskDeliveries");
            entity.HasKey(d => d.TaskId);
            entity.HasIndex(d => d.IssueKey);
        });

        modelBuilder.Entity<PrReview>(entity =>
        {
            entity.ToTable("PrReviews");
            entity.HasKey(r => r.Id);
            entity.HasIndex(r => new { r.TaskId, r.HeadSha }).IsUnique();
        });

        modelBuilder.Entity<PrConflict>(entity =>
        {
            entity.ToTable("PrConflicts");
            entity.HasKey(c => c.Id);
            entity.HasIndex(c => new { c.TaskId, c.PrNumber }).IsUnique();
        });

        modelBuilder.Entity<ExecutionChangeSummary>(entity =>
        {
            entity.ToTable("ExecutionChangeSummaries");
            entity.HasKey(s => s.Id);
            entity.HasIndex(s => s.ExecutionId).IsUnique();
            entity.HasIndex(s => new { s.RepositoryId, s.CreatedAt });
            entity.HasIndex(s => new { s.JiraIssueKey, s.CreatedAt });
        });

        modelBuilder.Entity<TaskDependencyEdge>(entity =>
        {
            entity.ToTable("TaskDependencies");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.IssueKey, e.DependsOnIssueKey }).IsUnique();
            entity.HasIndex(e => e.IssueKey);
            entity.HasIndex(e => e.DependsOnIssueKey);
        });

        modelBuilder.Entity<JiraDependencyState>(entity =>
        {
            entity.ToTable("JiraDependencyStates");
            entity.HasKey(s => s.IssueKey);
        });

        modelBuilder.Entity<MergeReservation>(entity =>
        {
            entity.ToTable("MergeReservations");
            entity.HasKey(m => m.Resource);
        });

        // Requirement Sync
        modelBuilder.Entity<RequirementSourceConfig>(entity =>
        {
            entity.ToTable("RequirementSources");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.AuthorizedActorIdsJson).HasDefaultValue("[120291698]").IsRequired();
            entity.Property(r => r.AllowedProjectIdsJson).HasDefaultValue("[]").IsRequired();
            entity.Property(r => r.RequireMergedPrProvenance).HasDefaultValue(true);
            entity.HasIndex(r => new { r.RepoOwner, r.RepoName, r.Branch }).IsUnique();
        });

        modelBuilder.Entity<IncomingRequirement>(entity =>
        {
            entity.ToTable("IncomingRequirements");
            entity.HasKey(r => r.Id);
            entity.Property(r => r.KnowledgeCommit).HasDefaultValue("").IsRequired();
            entity.Property(r => r.ValidationStatus).HasConversion<string>().IsRequired();
            entity.Property(r => r.ProcessingState).HasConversion<string>().IsRequired();
            entity.HasIndex(r => new { r.RequirementId, r.Version }).IsUnique();
            entity.HasIndex(r => new { r.ProjectId, r.ProcessingState });
        });

        modelBuilder.Entity<RequirementJiraMapping>(entity =>
        {
            entity.ToTable("RequirementJiraMappings");
            entity.HasKey(m => m.Id);
            entity.HasIndex(m => m.ProjectId).IsUnique();
        });

        modelBuilder.Entity<RequirementJiraTicket>(entity =>
        {
            entity.ToTable("RequirementJiraTickets");
            entity.HasKey(t => t.Id);
            entity.HasIndex(t => t.CorrelationKey).IsUnique();
            entity.HasIndex(t => new { t.RequirementId, t.RequirementVersion, t.TaskId }).IsUnique();
        });

        modelBuilder.Entity<RequirementSyncEvent>(entity =>
        {
            entity.ToTable("RequirementSyncEvents");
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => new { e.RequirementId, e.RequirementVersion, e.CreatedAtUtc });
        });

        // System
        modelBuilder.Entity<AdminUser>(entity =>
        {
            entity.ToTable("Admins");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Username).HasMaxLength(64).IsRequired();
            entity.HasIndex(a => a.Username).IsUnique();
        });

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.ToTable("Settings");
            entity.HasKey(s => s.Key);
            entity.Property(s => s.Key).HasMaxLength(64);
        });

        modelBuilder.Entity<ActivityLog>(entity =>
        {
            entity.ToTable("Activity");
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Kind).HasMaxLength(64).IsRequired();
            entity.HasIndex(a => a.TimestampUtc);
        });
    }
}
