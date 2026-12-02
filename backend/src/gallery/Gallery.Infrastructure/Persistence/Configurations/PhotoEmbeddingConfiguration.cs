using Gallery.Domain.Photos;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gallery.Persistence.Configurations;

public sealed class PhotoEmbeddingConfiguration : IEntityTypeConfiguration<PhotoEmbedding>
{
    public void Configure(EntityTypeBuilder<PhotoEmbedding> builder)
    {
        builder.HasKey(embedding => embedding.PhotoId);
        builder.Property(embedding => embedding.ModelId).HasMaxLength(200).IsRequired();
        builder.Property(embedding => embedding.CreatedAt).IsRequired();
        builder.Property(embedding => embedding.Value).HasColumnType("vector(1536)").IsRequired();

        builder.HasOne<Photo>()
            .WithOne()
            .HasForeignKey<PhotoEmbedding>(embedding => embedding.PhotoId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
