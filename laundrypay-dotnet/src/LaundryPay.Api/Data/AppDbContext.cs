using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LaundryPay.Api.Data;

/// <summary>
/// The PostgreSQL database. Table and column names are snake_case
/// (see UseSnakeCaseNamingConvention in Program.cs), e.g. machines.price_paise.
/// </summary>
public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<Operator> Operators => Set<Operator>();
    public DbSet<Machine> Machines => Set<Machine>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<DeviceCommand> Commands => Set<DeviceCommand>();
    public DbSet<Refund> Refunds => Set<Refund>();
    public DbSet<LedgerEntry> Ledger => Set<LedgerEntry>();
    public DbSet<NotificationLog> Notifications => Set<NotificationLog>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Machine>().HasIndex(x => x.Code).IsUnique();
        b.Entity<Machine>().HasOne<Operator>().WithMany().HasForeignKey(x => x.OperatorId);

        b.Entity<Session>().HasIndex(x => new { x.MachineId, x.State });
        b.Entity<Session>().HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId);

        b.Entity<Payment>().HasIndex(x => x.OrderId).IsUnique();
        b.Entity<Payment>().HasIndex(x => x.SessionId);
        b.Entity<Payment>().HasOne<Session>().WithMany().HasForeignKey(x => x.SessionId);

        b.Entity<DeviceCommand>().HasOne<Session>().WithMany().HasForeignKey(x => x.SessionId);
        b.Entity<DeviceCommand>().HasOne<Machine>().WithMany().HasForeignKey(x => x.MachineId);

        b.Entity<Refund>().HasIndex(x => x.SessionId);
        b.Entity<Refund>().HasOne<Session>().WithMany().HasForeignKey(x => x.SessionId);

        b.Entity<LedgerEntry>().HasIndex(x => x.SessionId);
        b.Entity<LedgerEntry>().Property(x => x.Meta).HasColumnType("jsonb");
    }
}
