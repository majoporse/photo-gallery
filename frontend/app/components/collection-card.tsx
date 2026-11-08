import { Link } from "react-router";
import type { CollectionSummary } from "~/api/generated/model";
import { PhotoMedia } from "~/components/photo-media";
import { COMPACT_GRID_SIZES, GRID_SIZES } from "~/lib/images";
import { useRootData } from "~/lib/root-data";
import { cn } from "~/lib/utils";

export function CollectionCard({
  collection,
  priority = false,
  naturalAspect = false,
  compact = false,
}: {
  collection: CollectionSummary;
  priority?: boolean;
  naturalAspect?: boolean;
  /** Small fixed-aspect card for home-page previews; ignores `naturalAspect`. */
  compact?: boolean;
}) {
  const { imageBaseUrl } = useRootData();
  const Heading = compact ? "h3" : "h2";
  const aspectRatio =
    !compact && naturalAspect && collection.cover
      ? `${collection.cover.width} / ${collection.cover.height}`
      : undefined;

  return (
    <article className="border border-rule">
      <Link
        to={`/collections/${collection.slug}`}
        className="block focus-visible:outline-2 focus-visible:outline-offset-4 focus-visible:outline-accent"
      >
        <div
          className={cn(
            "w-full overflow-hidden bg-surface",
            aspectRatio ? undefined : "aspect-4/3",
          )}
          style={{ aspectRatio }}
        >
          {collection.cover ? (
            <PhotoMedia
              photo={collection.cover}
              imageBaseUrl={imageBaseUrl}
              sizes={compact ? COMPACT_GRID_SIZES : GRID_SIZES}
              loading={priority ? "eager" : "lazy"}
              fetchPriority={priority ? "high" : "auto"}
              alt={`Cover photograph for ${collection.name}`}
              imgClassName="h-full w-full object-cover"
            />
          ) : null}
        </div>
        <div
          className={cn(
            "border-t border-rule",
            compact ? "px-2 py-2" : "px-3 py-3",
          )}
        >
          <Heading
            className={cn(
              "font-heading leading-tight",
              compact ? "text-base" : "text-xl",
            )}
          >
            {collection.name}
          </Heading>
          <p
            className={cn(
              "text-muted-foreground",
              compact ? "mt-0.5 text-[11px]" : "mt-1 text-xs",
            )}
          >
            {collection.photoCount} photographs
          </p>
        </div>
      </Link>
    </article>
  );
}
