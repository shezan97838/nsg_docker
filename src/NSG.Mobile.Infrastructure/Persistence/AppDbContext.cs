using Microsoft.EntityFrameworkCore;
using NSG.Mobile.Domain.Entities;

namespace NSG.Mobile.Infrastructure.Persistence;

/// <summary>
/// Application database context — the single DbContext for the NSG Mobile API.
/// EF Core 10 Code First with MySQL 8.x (Microting provider).
/// </summary>
public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<OtpRequest> OtpRequests => Set<OtpRequest>();
    public DbSet<RankHierarchy> RankHierarchies => Set<RankHierarchy>();
    public DbSet<State> States => Set<State>();
    public DbSet<UserPis> UsersPis => Set<UserPis>();
    public DbSet<NsgUnit> NsgUnits => Set<NsgUnit>();
    public DbSet<EducationQualification> EducationQualifications => Set<EducationQualification>();
    public DbSet<Religion> Religions => Set<Religion>();
    public DbSet<ParentDepartmentRank> ParentDepartmentRanks => Set<ParentDepartmentRank>();
    public DbSet<NsgTrade> NsgTrades => Set<NsgTrade>();
    public DbSet<PdTrade> PdTrades => Set<PdTrade>();
    public DbSet<MobileUserProfile> MobileUserProfiles => Set<MobileUserProfile>();
    public DbSet<ApproveMobileUser> ApproveMobileUsers => Set<ApproveMobileUser>();
    public DbSet<MobileAuthGrant> MobileAuthGrants => Set<MobileAuthGrant>();
    public DbSet<MobileRefreshToken> MobileRefreshTokens => Set<MobileRefreshToken>();
    public DbSet<AdminRole> AdminRoles => Set<AdminRole>();
    public DbSet<AdminProfile> AdminProfiles => Set<AdminProfile>();
    public DbSet<AdminRefreshToken> AdminRefreshTokens => Set<AdminRefreshToken>();
    public DbSet<AdminPasswordResetGrant> AdminPasswordResetGrants => Set<AdminPasswordResetGrant>();
    public DbSet<GrievanceCategory> GrievanceCategories => Set<GrievanceCategory>();
    public DbSet<Grievance> Grievances => Set<Grievance>();
    public DbSet<DgMessage> DgMessages => Set<DgMessage>();
    public DbSet<Banner> Banners => Set<Banner>();
    public DbSet<GrievanceStatusLog> GrievanceStatusLogs => Set<GrievanceStatusLog>();
    public DbSet<PersonnelLeaveRecord> PersonnelLeaveRecords => Set<PersonnelLeaveRecord>();
    public DbSet<PersonnelLeaveHistory> PersonnelLeaveHistory => Set<PersonnelLeaveHistory>();
    public DbSet<PersonnelLeaveUploadBatch> PersonnelLeaveUploadBatches => Set<PersonnelLeaveUploadBatch>();
    public DbSet<PersonnelLeaveUploadError> PersonnelLeaveUploadErrors => Set<PersonnelLeaveUploadError>();
    public DbSet<PisUploadBatch> PisUploadBatches => Set<PisUploadBatch>();
    public DbSet<PisUploadBatchRecord> PisUploadBatchRecords => Set<PisUploadBatchRecord>();
    public DbSet<PisUploadBatchError> PisUploadBatchErrors => Set<PisUploadBatchError>();
    public DbSet<PisOwnershipTransfer> PisOwnershipTransfers => Set<PisOwnershipTransfer>();
    public DbSet<SalarySlipUploadBatch> SalarySlipUploadBatches => Set<SalarySlipUploadBatch>();
    public DbSet<SalarySlip> SalarySlips => Set<SalarySlip>();
    public DbSet<PersonnelForm16> PersonnelForm16 => Set<PersonnelForm16>();
    public DbSet<DigitalLibraryItem> DigitalLibrary => Set<DigitalLibraryItem>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // Apply all IEntityTypeConfiguration<T> classes from this assembly
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        modelBuilder.ApplyConfiguration(new Configurations.RankHierarchyConfiguration());

        // Table names are explicit in each configuration; this validates them and names columns, keys, indexes and foreign keys.
        DatabaseNamingStandard.Apply(modelBuilder);
    }
}
