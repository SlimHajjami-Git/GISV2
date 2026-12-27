using GisAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GisAPI.Infrastructure.Persistence.Configurations;

/// <summary>Journal d'erreurs (migration 070).</summary>
public class SystemErrorConfiguration : IEntityTypeConfiguration<SystemError>
{
    public void Configure(EntityTypeBuilder<SystemError> builder)
    {
        builder.ToTable("system_errors");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasColumnName("id");
        builder.Property(e => e.Fingerprint).HasColumnName("fingerprint").HasMaxLength(64).IsRequired();
        builder.Property(e => e.GroupKey).HasColumnName("group_key").HasMaxLength(64).IsRequired();
        builder.Property(e => e.Severity).HasColumnName("severity").HasMaxLength(10).IsRequired();
        builder.Property(e => e.Service).HasColumnName("service").HasMaxLength(20).IsRequired();
        builder.Property(e => e.Origin).HasColumnName("origin").HasMaxLength(20).IsRequired();
        builder.Property(e => e.Code).HasColumnName("code").HasMaxLength(80).IsRequired();
        builder.Property(e => e.Component).HasColumnName("component").HasMaxLength(200);
        builder.Property(e => e.Location).HasColumnName("location").HasMaxLength(300);
        builder.Property(e => e.Message).HasColumnName("message").IsRequired();
        builder.Property(e => e.Detail).HasColumnName("detail");
        builder.Property(e => e.HttpMethod).HasColumnName("http_method").HasMaxLength(10);
        builder.Property(e => e.HttpPath).HasColumnName("http_path").HasMaxLength(300);
        builder.Property(e => e.HttpStatus).HasColumnName("http_status");
        builder.Property(e => e.Page).HasColumnName("page").HasMaxLength(300);
        builder.Property(e => e.TraceIds).HasColumnName("trace_ids").HasColumnType("text[]");
        builder.Property(e => e.CompanyId).HasColumnName("company_id");
        builder.Property(e => e.UserId).HasColumnName("user_id");
        builder.Property(e => e.VehicleId).HasColumnName("vehicle_id");
        builder.Property(e => e.DeviceId).HasColumnName("device_id");
        builder.Property(e => e.DeviceUid).HasColumnName("device_uid").HasMaxLength(50);
        builder.Property(e => e.Mat).HasColumnName("mat").HasMaxLength(50);
        builder.Property(e => e.Context).HasColumnName("context").HasColumnType("jsonb");
        builder.Property(e => e.Occurrences).HasColumnName("occurrences");
        builder.Property(e => e.FirstSeenAt).HasColumnName("first_seen_at");
        builder.Property(e => e.LastSeenAt).HasColumnName("last_seen_at");
        builder.Property(e => e.ResolvedAt).HasColumnName("resolved_at");
        builder.Property(e => e.ResolvedByUserId).HasColumnName("resolved_by_user_id");
        builder.Property(e => e.ReopenedCount).HasColumnName("reopened_count");
        builder.HasIndex(e => e.Fingerprint).IsUnique();
    }
}
