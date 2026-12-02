using System.ComponentModel.DataAnnotations;
using System.Text;
using Gallery.Api.Configuration;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.Options;

namespace Gallery.Api.Controllers;

public sealed class SearchQuery : IValidatableObject
{
    [Required]
    [BindRequired]
    [FromQuery(Name = "q")]
    public string? Q { get; set; }

    [Range(1, 60)]
    [FromQuery(Name = "limit")]
    public int? Limit { get; set; }

    public string ResolveQuery() => Q?.Trim() ?? string.Empty;
    public int ResolveLimit() => Limit ?? 24;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        var options = (validationContext.GetService(typeof(IOptions<SearchOptions>)) as IOptions<SearchOptions>)
            ?.Value ?? new SearchOptions();
        var meaningfulCharacters = 0;
        foreach (var rune in ResolveQuery().EnumerateRunes())
        {
            if (Rune.IsLetterOrDigit(rune))
            {
                meaningfulCharacters++;
            }
        }

        if (meaningfulCharacters < 2)
        {
            yield return new ValidationResult(
                "Enter at least two letters or numbers.",
                [nameof(Q)]);
        }
        else if (ResolveQuery().Length > options.MaxQueryLength)
        {
            yield return new ValidationResult(
                $"Enter no more than {options.MaxQueryLength} characters.",
                [nameof(Q)]);
        }
    }
}
