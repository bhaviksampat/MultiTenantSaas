using System.Linq.Expressions;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using MultiTenantSaas.Abstractions.Context;
using MultiTenantSaas.Abstractions.Primitives;

namespace MultiTenantSaas.EntityFrameworkCore;

/// <summary>
/// Optional convenience base class for greenfield domain DbContexts implementing <see cref="ITenantFilteredDbContext"/>.
/// Existing DbContexts can implement <see cref="ITenantFilteredDbContext"/> directly and call <see cref="TenantModelBuilderExtensions.ApplyMultiTenantSaas"/>.
/// </summary>
public abstract class MultiTenantDbContextBase : DbContext, ITenantFilteredDbContext
{
    private readonly ITenantContextAccessor _tenantContextAccessor;
    private bool _isBindingLocked;
    private TenantId _boundTenantId = TenantId.Empty;
    private bool _boundHasActiveTenant;
    private bool _boundIsBypassActive;

    protected MultiTenantDbContextBase(DbContextOptions options, ITenantContextAccessor tenantContextAccessor)
        : base(options)
    {
        ArgumentNullException.ThrowIfNull(tenantContextAccessor);
        _tenantContextAccessor = tenantContextAccessor;
    }

    public TenantId CurrentTenantIdOrEmpty
    {
        get
        {
            LockOrVerifyBinding();
            return _boundTenantId;
        }
    }

    public bool HasActiveTenant
    {
        get
        {
            LockOrVerifyBinding();
            return _boundHasActiveTenant;
        }
    }

    public bool IsTenantBypassActive
    {
        get
        {
            LockOrVerifyBinding();
            return _boundIsBypassActive;
        }
    }

    public virtual string? CurrentSchema => null;

    /// <summary>
    /// Throws <see cref="MultiTenantSaas.Abstractions.Exceptions.TenantAuthorizationException"/> if the ambient
    /// tenant context switched after this <see cref="DbContext"/> bound its tenant identity.
    /// </summary>
    public void EnsureTenantBindingUnchanged() => LockOrVerifyBinding();

    private void LockOrVerifyBinding()
    {
        var current = _tenantContextAccessor.Current;
        var currentId = current is null || current.IsBypassActive ? TenantId.Empty : current.TenantId;
        var currentHasActive = current is not null && !current.IsBypassActive && !current.TenantId.IsEmpty;
        var currentIsBypass = current?.IsBypassActive == true;

        if (!_isBindingLocked)
        {
            _boundTenantId = currentId;
            _boundHasActiveTenant = currentHasActive;
            _boundIsBypassActive = currentIsBypass;
            _isBindingLocked = true;
            return;
        }

        if (_boundTenantId != currentId ||
            _boundHasActiveTenant != currentHasActive ||
            _boundIsBypassActive != currentIsBypass)
        {
            throw new MultiTenantSaas.Abstractions.Exceptions.TenantAuthorizationException(
                "tenant.dbcontext_tenant_switch",
                $"DbContext tenant binding is immutable for its lifetime. Bound='{_boundTenantId}' (Bypass={_boundIsBypassActive}), Current='{currentId}' (Bypass={currentIsBypass}). Do not reuse or pool DbContext instances across tenant boundaries.",
                isSecurityViolation: true);
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        ArgumentNullException.ThrowIfNull(configurationBuilder);
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<TenantId>().HaveConversion<TenantIdValueConverter>();
        configurationBuilder.Properties<TenantId?>().HaveConversion<NullableTenantIdValueConverter>();
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyMultiTenantSaas(this);
    }
}

/// <summary>
/// Opt-in EF Core 10 model-building conventions applying separate Named Query Filters
/// (<see cref="TenantQueryFilterNames.TenantFilter"/> and <see cref="TenantQueryFilterNames.SoftDeleteFilter"/>),
/// required constraints, and tenant indexes.
/// </summary>
public static class TenantModelBuilderExtensions
{
    private static readonly MethodInfo ConfigureTenantFilterMethod = typeof(TenantModelBuilderExtensions)
        .GetMethod(nameof(ConfigureTenantFilter), BindingFlags.NonPublic | BindingFlags.Static)!;

    private static readonly MethodInfo ConfigureSoftDeleteFilterMethod = typeof(TenantModelBuilderExtensions)
        .GetMethod(nameof(ConfigureSoftDeleteFilter), BindingFlags.NonPublic | BindingFlags.Static)!;

    public static ModelBuilder ApplyMultiTenantSaas(
        this ModelBuilder modelBuilder,
        ITenantFilteredDbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        ArgumentNullException.ThrowIfNull(dbContext);

        if (!string.IsNullOrWhiteSpace(dbContext.CurrentSchema))
        {
            var validatedSchema = TenantSchemaValidator.Validate(dbContext.CurrentSchema);
            modelBuilder.HasDefaultSchema(validatedSchema);
        }

        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var clrType = entityType.ClrType;
            if (entityType.IsOwned() || clrType.IsAbstract)
            {
                continue;
            }

            if (typeof(ITenantScoped).IsAssignableFrom(clrType))
            {
                var builder = modelBuilder.Entity(clrType);
                builder.Property(nameof(ITenantScoped.TenantId))
                    .HasConversion<TenantIdValueConverter>()
                    .IsRequired();
                builder.HasIndex(nameof(ITenantScoped.TenantId));

                ConfigureTenantFilterMethod
                    .MakeGenericMethod(clrType)
                    .Invoke(null, [modelBuilder, dbContext]);
            }

            if (typeof(ISoftDeletable).IsAssignableFrom(clrType))
            {
                ConfigureSoftDeleteFilterMethod
                    .MakeGenericMethod(clrType)
                    .Invoke(null, [modelBuilder]);
            }
        }

        return modelBuilder;
    }

    private static void ConfigureTenantFilter<TEntity>(ModelBuilder modelBuilder, ITenantFilteredDbContext dbContext)
        where TEntity : class, ITenantScoped
    {
        // Evaluated dynamically per query execution against dbContext instance properties (zero .Value dereference).
        // Fails closed (0 rows) when HasActiveTenant is false and IsTenantBypassActive is false.
        Expression<Func<TEntity, bool>> filter = entity =>
            dbContext.IsTenantBypassActive ||
            (dbContext.HasActiveTenant && entity.TenantId == dbContext.CurrentTenantIdOrEmpty);

        modelBuilder.Entity<TEntity>().HasQueryFilter(TenantQueryFilterNames.TenantFilter, filter);
    }

    private static void ConfigureSoftDeleteFilter<TEntity>(ModelBuilder modelBuilder)
        where TEntity : class, ISoftDeletable
    {
        modelBuilder.Entity<TEntity>().HasQueryFilter(
            TenantQueryFilterNames.SoftDeleteFilter,
            entity => !entity.IsDeleted);
    }
}
