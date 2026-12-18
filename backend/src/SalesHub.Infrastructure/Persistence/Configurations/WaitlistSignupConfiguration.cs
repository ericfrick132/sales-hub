using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using SalesHub.Core.Domain.Entities;

namespace SalesHub.Infrastructure.Persistence.Configurations;

public class WaitlistSignupConfiguration : IEntityTypeConfiguration<WaitlistSignup>
{
    public void Configure(EntityTypeBuilder<WaitlistSignup> b)
    {
        b.ToTable("waitlist_signups");
        b.HasKey(x => x.Id);
        b.Property(x => x.ProductKey).IsRequired().HasMaxLength(40);
        b.Property(x => x.Name).IsRequired().HasMaxLength(80);
        b.Property(x => x.Business).HasMaxLength(120);
        b.Property(x => x.Phone).IsRequired().HasMaxLength(32);
        b.Property(x => x.Email).HasMaxLength(120);
        b.Property(x => x.Page).HasMaxLength(200);
        // Un número, un lugar en la lista: si vuelve a anotarse se actualiza la fila.
        b.HasIndex(x => new { x.ProductKey, x.Phone }).IsUnique();
        b.HasIndex(x => new { x.ProductKey, x.CreatedAt });
    }
}
