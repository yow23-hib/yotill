using Microsoft.EntityFrameworkCore;

namespace Yotill.Data;

public sealed class YotillDbContext(DbContextOptions<YotillDbContext> options) : DbContext(options)
{
    public DbSet<Merchant> Merchants => Set<Merchant>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<PaymentAttempt> PaymentAttempts => Set<PaymentAttempt>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Merchant>(e =>
        {
            e.HasIndex(m => m.DashboardTokenHash).IsUnique();
            e.HasMany(m => m.Invoices).WithOne(i => i.Merchant!).HasForeignKey(i => i.MerchantId);
        });

        b.Entity<Invoice>(e =>
        {
            e.Property(i => i.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(i => i.NgnAmount).HasPrecision(18, 2);
            e.Property(i => i.UsdcAmount).HasPrecision(18, 6);
            e.Property(i => i.RateNgnPerUsdc).HasPrecision(18, 6);
            e.Property(i => i.UsdcReceived).HasPrecision(18, 6);
            e.Property(i => i.PaidTokenAmount).HasPrecision(38, 12);
            // Unique, NULLs allowed (EF adds the "IS NOT NULL" filter on SQL Server).
            e.HasIndex(i => i.TxSignature).IsUnique();
            e.HasIndex(i => new { i.MerchantId, i.CreatedAt });
        });

        b.Entity<PaymentAttempt>(e =>
        {
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(12);
            e.HasOne(a => a.Invoice).WithMany().HasForeignKey(a => a.InvoiceId);
            e.HasIndex(a => new { a.InvoiceId, a.CreatedAt });
        });
    }
}
