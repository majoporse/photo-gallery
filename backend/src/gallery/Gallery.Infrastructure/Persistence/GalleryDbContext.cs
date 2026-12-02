using Gallery.Domain.Collections;
using Gallery.Domain.Photos;
using Gallery.Domain.Uploads;
using Microsoft.EntityFrameworkCore;

namespace Gallery.Persistence;

public sealed class GalleryDbContext(DbContextOptions<GalleryDbContext> options) : DbContext(options)
{
    public DbSet<Collection> Collections => Set<Collection>();
    public DbSet<Photo> Photos => Set<Photo>();
    public DbSet<Upload> Uploads => Set<Upload>();
    public DbSet<PhotoEmbedding> PhotoEmbeddings => Set<PhotoEmbedding>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(GalleryDbContext).Assembly);
    }
}
