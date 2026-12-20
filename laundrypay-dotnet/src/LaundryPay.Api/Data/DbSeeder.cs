using LaundryPay.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace LaundryPay.Api.Data;

/// <summary>Demo data, inserted only when the database is empty.</summary>
public static class DbSeeder
{
    public static async Task SeedAsync(AppDbContext db, AppSettings cfg)
    {
        if (await db.Operators.AnyAsync()) return;

        var op = new Operator { Name = "Demo Laundromat, Hyderabad", GstNo = "36ABCDE1234F1Z5" };
        db.Operators.Add(op);
        await db.SaveChangesAsync();

        Machine M(string code, string name, string type, long price, int cycle) => new()
        {
            Code = code, OperatorId = op.Id, Name = name, Location = "Demo Laundromat, Madhapur",
            Type = type, PricePaise = price, CycleSeconds = cycle, DeviceKey = cfg.DeviceKey,
        };

        db.Machines.AddRange(
            M("WASH-01", "Washer 1", "washer", 3000, 60),
            M("DRY-01", "Dryer 1", "dryer", 2000, 45),
            // WASH-02 never gets a simulated device, so it always shows "offline" - handy for testing that state.
            M("WASH-02", "Washer 2", "washer", 3000, 60));
        await db.SaveChangesAsync();
    }
}
