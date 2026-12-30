using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalesHub.Core.Domain.Entities;

namespace SalesHub.Infrastructure.Persistence.Configurations;

public class WebSessionConfiguration : IEntityTypeConfiguration<WebSession>
{
    public void Configure(EntityTypeBuilder<WebSession> b)
    {
        b.ToTable("web_sessions");
        b.HasKey(x => x.Id);
        b.Property(x => x.Id).ValueGeneratedNever();
        b.Property(x => x.Site).IsRequired().HasMaxLength(40);
        b.Property(x => x.EntryPath).IsRequired().HasMaxLength(200);
        b.Property(x => x.LastPath).IsRequired().HasMaxLength(200);
        b.Property(x => x.Referrer).HasMaxLength(500);
        b.Property(x => x.Source).HasMaxLength(120);
        b.Property(x => x.Medium).HasMaxLength(120);
        b.Property(x => x.Campaign).HasMaxLength(200);
        b.Property(x => x.AdId).HasMaxLength(120);
        b.Property(x => x.ClickId).HasMaxLength(300);
        b.Property(x => x.ClickIdType).HasMaxLength(10);
        b.Property(x => x.Device).IsRequired().HasMaxLength(20);
        b.Property(x => x.UserAgent).HasMaxLength(400);
        b.Property(x => x.Language).HasMaxLength(20);
        b.Property(x => x.TimeZone).HasMaxLength(60);
        b.Property(x => x.LastField).HasMaxLength(60);
        b.HasIndex(x => new { x.Site, x.StartedAt });
        b.HasIndex(x => x.VisitorId);
        // Si se borra el lead, la visita queda.
        b.HasOne(x => x.Lead).WithMany().HasForeignKey(x => x.LeadId).OnDelete(DeleteBehavior.SetNull);
    }
}

public class WebSessionChunkConfiguration : IEntityTypeConfiguration<WebSessionChunk>
{
    public void Configure(EntityTypeBuilder<WebSessionChunk> b)
    {
        b.ToTable("web_session_chunks");
        b.HasKey(x => x.Id);
        // Un pedazo que se reintenta no se guarda dos veces.
        b.HasIndex(x => new { x.SessionId, x.LoadId, x.Seq }).IsUnique();
        b.HasOne<WebSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
    }
}

public class WebSessionMarkConfiguration : IEntityTypeConfiguration<WebSessionMark>
{
    public void Configure(EntityTypeBuilder<WebSessionMark> b)
    {
        b.ToTable("web_session_marks");
        b.HasKey(x => x.Id);
        b.Property(x => x.Path).IsRequired().HasMaxLength(200);
        b.Property(x => x.Name).IsRequired().HasMaxLength(40);
        b.Property(x => x.Detail).HasColumnType("jsonb");
        b.HasIndex(x => new { x.SessionId, x.At });
        b.HasIndex(x => new { x.Path, x.Name, x.At });
        b.HasOne<WebSession>().WithMany().HasForeignKey(x => x.SessionId).OnDelete(DeleteBehavior.Cascade);
    }
}
