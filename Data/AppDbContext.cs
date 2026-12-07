using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Picme.Data;

public class AppDbContext : IdentityDbContext<ApplicationUser>, IDataProtectionKeyContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options) : base(options)
    {
    }

    public DbSet<Album> Albums => Set<Album>();
    public DbSet<AlbumMember> AlbumMembers => Set<AlbumMember>();
    public DbSet<Photo> Photos => Set<Photo>();
    public DbSet<PhotoFace> PhotoFaces => Set<PhotoFace>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void OnModelCreating(ModelBuilder builder)
    {
        builder.HasDefaultSchema(DatabaseConnectionHelper.SchemaName);
        base.OnModelCreating(builder);

        builder.Entity<ApplicationUser>(e =>
        {
            e.Property(u => u.DisplayName).HasMaxLength(120).IsRequired();
            e.Property(u => u.StorageLimitBytes).HasDefaultValue(2_147_483_648L);
            e.Property(u => u.StorageUsedBytes).HasDefaultValue(0L);
        });

        builder.Entity<Album>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Title).HasMaxLength(160).IsRequired();
            e.Property(a => a.Slug).HasMaxLength(180).IsRequired();
            e.Property(a => a.AccessToken).HasMaxLength(128).IsRequired();
            e.HasIndex(a => a.Slug).IsUnique();

            e.HasOne(a => a.OwnerUser)
                .WithMany(u => u.OwnedAlbums)
                .HasForeignKey(a => a.OwnerUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<AlbumMember>(e =>
        {
            e.HasKey(m => m.Id);
            e.Property(m => m.Role).HasConversion<string>().HasMaxLength(32);
            e.HasIndex(m => new { m.AlbumId, m.UserId }).IsUnique();

            e.HasOne(m => m.Album)
                .WithMany(a => a.Members)
                .HasForeignKey(m => m.AlbumId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(m => m.User)
                .WithMany(u => u.AlbumMemberships)
                .HasForeignKey(m => m.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        builder.Entity<Photo>(e =>
        {
            e.HasKey(p => p.Id);
            e.Property(p => p.UploaderName).HasMaxLength(120).IsRequired();
            e.Property(p => p.QuotaChargedUserId).IsRequired();
            e.Property(p => p.StorageKey).HasMaxLength(300).IsRequired();
            e.Property(p => p.ThumbnailKey).HasMaxLength(300).IsRequired();
            e.Property(p => p.OriginalFileName).HasMaxLength(260).IsRequired();
            e.Property(p => p.ContentType).HasMaxLength(80).IsRequired();

            e.HasIndex(p => p.AlbumId);

            e.HasOne(p => p.Album)
                .WithMany(a => a.Photos)
                .HasForeignKey(p => p.AlbumId)
                .OnDelete(DeleteBehavior.Cascade);

            e.HasOne(p => p.UploaderUser)
                .WithMany()
                .HasForeignKey(p => p.UploaderUserId)
                .OnDelete(DeleteBehavior.SetNull);

            e.HasOne(p => p.QuotaChargedUser)
                .WithMany()
                .HasForeignKey(p => p.QuotaChargedUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        builder.Entity<PhotoFace>(e =>
        {
            e.HasKey(f => f.Id);
            e.HasIndex(f => f.AlbumId);

            e.HasOne(f => f.Photo)
                .WithMany(p => p.Faces)
                .HasForeignKey(f => f.PhotoId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
