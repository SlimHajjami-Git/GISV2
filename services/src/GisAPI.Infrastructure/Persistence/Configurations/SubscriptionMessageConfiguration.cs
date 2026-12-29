using GisAPI.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GisAPI.Infrastructure.Persistence.Configurations;

public class SubscriptionMessageConfiguration : IEntityTypeConfiguration<SubscriptionMessage>
{
    public void Configure(EntityTypeBuilder<SubscriptionMessage> builder)
    {
        builder.ToTable("subscription_messages");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Id).HasColumnName("id");
        builder.Property(e => e.CompanyId).HasColumnName("company_id");
        builder.Property(e => e.CompanyName).HasColumnName("company_name").HasMaxLength(255).IsRequired();
        builder.Property(e => e.UserId).HasColumnName("user_id");
        builder.Property(e => e.RecipientEmail).HasColumnName("recipient_email").HasMaxLength(255).IsRequired();
        builder.Property(e => e.Kind).HasColumnName("kind").HasMaxLength(40).IsRequired();
        builder.Property(e => e.DedupKey).HasColumnName("dedup_key").HasMaxLength(120).IsRequired();
        builder.Property(e => e.CycleExpiresAt).HasColumnName("cycle_expires_at");
        builder.Property(e => e.PeriodStartsAt).HasColumnName("period_starts_at");
        builder.Property(e => e.SubscriptionOrderId).HasColumnName("subscription_order_id");
        builder.Property(e => e.SubscriptionStatus).HasColumnName("subscription_status").HasMaxLength(30);
        builder.Property(e => e.Status).HasColumnName("status").HasMaxLength(20).IsRequired();
        builder.Property(e => e.Attempts).HasColumnName("attempts");
        builder.Property(e => e.NextAttemptAt).HasColumnName("next_attempt_at");
        builder.Property(e => e.LastError).HasColumnName("last_error").HasMaxLength(500);
        builder.Property(e => e.SentAt).HasColumnName("sent_at");
        builder.Property(e => e.CreatedAt).HasColumnName("created_at");
        builder.Property(e => e.UpdatedAt).HasColumnName("updated_at");
        builder.HasIndex(e => e.DedupKey).IsUnique();
    }
}
