using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Mvc;

namespace Gallery.Api.Controllers;

public sealed class SimilarQuery
{
    [Range(1, 60)]
    [FromQuery(Name = "limit")]
    public int? Limit { get; set; }

    public int ResolveLimit() => Limit ?? 24;
}
