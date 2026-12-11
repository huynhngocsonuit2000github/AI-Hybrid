using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace FactoryCentral.Infrastructure.Persistence;

public class FactoryCentralDbContextFactory : IDesignTimeDbContextFactory<FactoryCentralDbContext>
{
    public FactoryCentralDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<FactoryCentralDbContext>();
        optionsBuilder.UseSqlite("Data Source=factory-central-design.db");
        return new FactoryCentralDbContext(optionsBuilder.Options);
    }
}
