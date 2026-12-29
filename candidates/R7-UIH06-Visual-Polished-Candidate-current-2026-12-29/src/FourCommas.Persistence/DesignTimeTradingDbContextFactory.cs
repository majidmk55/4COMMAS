using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FourCommas.Persistence;

public sealed class DesignTimeTradingDbContextFactory : IDesignTimeDbContextFactory<TradingDbContext>
{
    public TradingDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<TradingDbContext>()
            .UseSqlite("Data Source=4commas-design-time.db")
            .Options;
        return new TradingDbContext(options);
    }
}
