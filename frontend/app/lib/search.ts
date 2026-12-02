import { ApiError } from "../api/http";

export type SearchFailure = "validation" | "unavailable";

export function readSearchQuery(url: URL): {
  query: string;
  redirectTo: string | null;
} {
  const rawQuery = url.searchParams.get("q");
  const query = rawQuery?.trim() ?? "";

  return {
    query,
    redirectTo:
      rawQuery !== null && rawQuery !== query
        ? query
          ? `/search?${new URLSearchParams({ q: query })}`
          : "/search"
        : null,
  };
}

export function searchFailure(error: unknown): SearchFailure | null {
  if (!(error instanceof ApiError)) {
    return null;
  }

  if (error.status === 400) {
    return "validation";
  }

  if (error.status === 429 || error.status === 503) {
    return "unavailable";
  }

  return null;
}
