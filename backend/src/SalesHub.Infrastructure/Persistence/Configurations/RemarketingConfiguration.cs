using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalesHub.Core.Domain.Entities;

namespace SalesHub.Infrastructure.Persistence.Configurations;

public class RemarketingSettingsConfiguration : IEntityTypeConfiguration<RemarketingSettings>
{
    public void Configure(EntityTypeBuilder<RemarketingSettings> b)
    {
        b.ToTable("remarketing_settings");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever(); // fila única (Id = 1)
        b.Property(x => x.SenderSellerIds).HasDefaultValueSql("'{}'");
        b.Property(x => x.ProductKeys).HasDefaultValueSql("'{}'");
        b.Property(x => x.SendWindows).HasDefaultValueSql("'{9-12}'");
        b.Property(x => x.SendWeekdays).HasDefaultValueSql("'{1,2,3,4}'");
    }
}

public class RemarketingAttemptConfiguration : IEntityTypeConfiguration<RemarketingAttempt>
{
    public void Configure(EntityTypeBuilder<RemarketingAttempt> b)
    {
        b.ToTable("remarketing_attempts");
        b.HasKey(x => x.Id);
        b.Property(x => x.Stage).HasMaxLength(40).IsRequired();
        b.Property(x => x.Message).IsRequired();
        b.HasOne(x => x.Lead).WithMany().HasForeignKey(x => x.LeadId).OnDelete(DeleteBehavior.Cascade);
        b.HasIndex(x => x.LeadId);
        b.HasIndex(x => new { x.SellerId, x.EnqueuedAt });
    }
}

public class ReplyIntentConfiguration : IEntityTypeConfiguration<ReplyIntent>
{
    public void Configure(EntityTypeBuilder<ReplyIntent> b)
    {
        b.ToTable("reply_intents");
        b.HasKey(x => x.Id);
        b.Property(x => x.Key).HasMaxLength(40).IsRequired();
        b.HasIndex(x => x.Key).IsUnique();
        b.Property(x => x.Name).HasMaxLength(120).IsRequired();
        b.Property(x => x.Pattern).IsRequired();
        b.Property(x => x.Action).HasMaxLength(40).IsRequired();
        b.Property(x => x.Examples).HasDefaultValueSql("'{}'");
        b.Property(x => x.ReplyByProduct)
            .HasConversion(
                v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null),
                v => string.IsNullOrWhiteSpace(v)
                    ? new Dictionary<string, string>()
                    : System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(v, (System.Text.Json.JsonSerializerOptions?)null)!,
                new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<Dictionary<string, string>>(
                    (a, b) => System.Text.Json.JsonSerializer.Serialize(a, (System.Text.Json.JsonSerializerOptions?)null) == System.Text.Json.JsonSerializer.Serialize(b, (System.Text.Json.JsonSerializerOptions?)null),
                    v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null).GetHashCode(),
                    v => new Dictionary<string, string>(v)))
            .HasColumnType("jsonb")
            .HasDefaultValueSql("'{}'::jsonb");
    }
}

public class IntentFeedbackConfiguration : IEntityTypeConfiguration<IntentFeedback>
{
    public void Configure(EntityTypeBuilder<IntentFeedback> b)
    {
        b.ToTable("intent_feedback");
        b.HasKey(x => x.Id);
        b.HasIndex(x => x.MessageId).IsUnique();
        b.HasIndex(x => x.LeadId);
        b.Property(x => x.IntentKey).HasMaxLength(40);
        b.Property(x => x.IntentAction).HasMaxLength(40);
        b.Property(x => x.Verdict).HasMaxLength(10).IsRequired();
        b.Property(x => x.CorrectKey).HasMaxLength(40);
        b.Property(x => x.CorrectAction).HasMaxLength(40);
    }
}

public class VideoCampaignConfiguration : IEntityTypeConfiguration<VideoCampaign>
{
    public void Configure(EntityTypeBuilder<VideoCampaign> b)
    {
        b.ToTable("video_campaigns");
        b.HasKey(x => x.Id);
        b.Property(x => x.Name).HasMaxLength(120).IsRequired();
        b.Property(x => x.ProductKey).HasMaxLength(64).IsRequired();
        b.Property(x => x.InstanceName).HasMaxLength(128).IsRequired();
        b.Property(x => x.Channel).HasMaxLength(16).IsRequired().HasDefaultValue(VideoCampaign.WhatsAppChannel);
        b.Property(x => x.EmailSubject).HasMaxLength(200);
        b.Property(x => x.Status).HasConversion<int>();
        b.Property(x => x.Weekdays).HasDefaultValueSql("'{1,2,3,4}'");
        b.HasOne(x => x.MediaAsset).WithMany().HasForeignKey(x => x.MediaAssetId).OnDelete(DeleteBehavior.Restrict);
        b.HasMany(x => x.Recipients).WithOne(r => r.Campaign!).HasForeignKey(r => r.CampaignId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class VideoCampaignRecipientConfiguration : IEntityTypeConfiguration<VideoCampaignRecipient>
{
    public void Configure(EntityTypeBuilder<VideoCampaignRecipient> b)
    {
        b.ToTable("video_campaign_recipients");
        b.HasKey(x => x.Id);
        b.Property(x => x.Status).HasConversion<int>();
        b.Property(x => x.Error).HasMaxLength(500);
        b.Property(x => x.Email).HasMaxLength(256);
        b.HasOne(x => x.Lead).WithMany().HasForeignKey(x => x.LeadId).OnDelete(DeleteBehavior.Cascade);
        // Un lead recibe cada campaña una sola vez.
        b.HasIndex(x => new { x.CampaignId, x.LeadId }).IsUnique();
        b.HasIndex(x => x.LeadId);
    }
}
