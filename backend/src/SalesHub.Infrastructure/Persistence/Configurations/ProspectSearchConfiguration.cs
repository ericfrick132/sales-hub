using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalesHub.Core.Domain.Entities;

namespace SalesHub.Infrastructure.Persistence.Configurations;

public class ProspectSearchConfiguration : IEntityTypeConfiguration<ProspectSearch>
{
    public void Configure(EntityTypeBuilder<ProspectSearch> b)
    {
        b.ToTable("prospect_searches");
        b.HasKey(x => x.Id);
        b.Property(x => x.ProductKey).HasMaxLength(64).IsRequired();
        b.Property(x => x.ArcaCode).HasMaxLength(6);
        b.Property(x => x.RubroKey).HasMaxLength(64);
        b.Property(x => x.ZoneKey).HasMaxLength(64).IsRequired();
        b.Property(x => x.Term).HasMaxLength(120).IsRequired();
        b.Property(x => x.Source).HasMaxLength(16).IsRequired().HasDefaultValue(ProspectSearch.SourcePlaces);
        b.Property(x => x.Status).HasMaxLength(16).IsRequired().HasDefaultValue(ProspectSearch.StatusDone);
        b.Property(x => x.Query).HasMaxLength(240);
        b.Property(x => x.Note).HasMaxLength(300);
        b.HasIndex(x => new { x.ProductKey, x.ArcaCode });
        b.HasIndex(x => new { x.ProductKey, x.CreatedAt });
    }
}

public class ProspectAutopilotConfiguration : IEntityTypeConfiguration<ProspectAutopilot>
{
    public void Configure(EntityTypeBuilder<ProspectAutopilot> b)
    {
        b.ToTable("prospect_autopilots");
        b.HasKey(x => x.ProductKey);
        b.Property(x => x.ProductKey).HasMaxLength(64);
        b.Property(x => x.LastNote).HasMaxLength(300);
        b.Property(x => x.Source).HasMaxLength(16).IsRequired().HasDefaultValue(ProspectSearch.SourceExtension);
    }
}
