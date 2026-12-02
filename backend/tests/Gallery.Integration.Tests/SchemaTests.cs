using Gallery.Domain.Collections;
using Gallery.Domain.Photos;
using Gallery.Persistence;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace Gallery.Integration.Tests;

[CollectionDefinition(nameof(PostgresCollection))]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>;

[Collection(nameof(PostgresCollection))]
public sealed class SchemaTests(PostgresFixture fixture)
{
    private static readonly DateTimeOffset Now = new(2026, 10, 25, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task One_fresh_migration_installs_pgvector()
    {
        await using var database = fixture.CreateContext();

        var applied = await database.Database.GetAppliedMigrationsAsync();
        var migration = Assert.Single(applied);
        Assert.EndsWith("FreshGalleryWithEmbeddings", migration);
        var version = await database.Database
            .SqlQueryRaw<string>("""SELECT extversion AS "Value" FROM pg_extension WHERE extname = 'vector'""")
            .SingleAsync();
        Assert.Equal("0.8.7", version);
    }

    [Fact]
    public async Task Physical_photo_deletion_cascades_to_its_embedding()
    {
        await using var database = fixture.CreateContext();
        var collection = Collection.Create("Embedding", $"embedding-{Ulid.NewUlid().ToString()[..10].ToLowerInvariant()}", Now);
        var values = new float[1536];
        values[0] = 1;
        var photo = Photo.Create(
            collection.Id,
            "original.jpg",
            new string('a', 64),
            1200,
            800,
            "{}",
            "#000000",
            Now,
            0);
        database.Collections.Add(collection);
        database.Photos.Add(photo);
        database.PhotoEmbeddings.Add(new PhotoEmbedding(photo.Id, "cohere/embed-5-fast", Now, new Vector(values)));
        await database.SaveChangesAsync();

        database.Photos.Remove(photo);
        await database.SaveChangesAsync();

        Assert.False(await database.PhotoEmbeddings.AnyAsync(embedding => embedding.PhotoId == photo.Id));
    }

    [Fact]
    public async Task Duplicate_slug_fails_but_a_soft_deleted_one_frees_it()
    {
        await using var database = fixture.CreateContext();

        var first = Collection.Create("Iceland", "iceland", Now);
        var second = Collection.Create("Other", "iceland", Now);
        database.Collections.Add(first);
        await database.SaveChangesAsync();

        database.Collections.Add(second);
        await Assert.ThrowsAsync<DbUpdateException>(() => database.SaveChangesAsync());

        database.ChangeTracker.Clear();
        var stored = await database.Collections.SingleAsync(collection => collection.Slug == "iceland");
        stored.SoftDelete(Now);
        await database.SaveChangesAsync();

        database.ChangeTracker.Clear();
        database.Collections.Add(Collection.Create("Reused", "iceland", Now));
        await database.SaveChangesAsync();

        Assert.Equal(1, await database.Collections.CountAsync(collection => collection.Slug == "iceland"));
    }

    [Fact]
    public async Task Soft_deleted_rows_are_invisible_unless_filters_are_ignored()
    {
        await using var database = fixture.CreateContext();

        var collection = Collection.Create("Hidden", "hidden", Now);
        database.Collections.Add(collection);
        await database.SaveChangesAsync();

        collection.SoftDelete(Now);
        await database.SaveChangesAsync();
        database.ChangeTracker.Clear();

        Assert.False(await database.Collections.AnyAsync(candidate => candidate.Id == collection.Id));
        Assert.True(await database.Collections
            .IgnoreQueryFilters()
            .AnyAsync(candidate => candidate.Id == collection.Id));
    }

    [Fact]
    public void Position_cannot_be_negative()
    {
        var collection = Collection.Create("Bad", "bad", Now);

        Assert.Throws<ArgumentOutOfRangeException>(() => collection.MoveTo(-1, Now));
    }
}
