import type { PhotoSummary } from "../api/generated/model";
import { PhotoCard } from "./photo-card";

export function SearchResults({
  photos,
}: {
  photos: readonly PhotoSummary[];
}) {
  if (photos.length === 0) {
    return (
      <div role="status" className="mt-10 border-y border-rule py-10">
        <h2 className="font-heading text-2xl tracking-tight">
          No searchable photographs yet
        </h2>
        <p className="mt-3 max-w-xl text-muted-foreground">
          The archive has no searchable photographs available right now. Please
          browse the collections or try again later.
        </p>
      </div>
    );
  }

  return (
    <section aria-label="Search results" className="mt-10">
      <p className="text-sm text-muted-foreground">
        {photos.length} {photos.length === 1 ? "photograph" : "photographs"},
        closest first
      </p>
      <ul className="mt-5 grid grid-cols-1 gap-5 sm:grid-cols-2 lg:grid-cols-3">
        {photos.map((photo, index) => (
          <li key={photo.id}>
            <PhotoCard
              photo={photo}
              priority={index < 3}
              naturalAspect
            />
          </li>
        ))}
      </ul>
    </section>
  );
}
