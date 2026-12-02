import { HydrationBoundary } from "@tanstack/react-query";
import { Form, redirect, useLoaderData } from "react-router";
import {
  getSearchPhotosQueryKey,
  getSearchPhotosQueryOptions,
  useSearchPhotos,
} from "~/api/generated/gallery";
import { RouteError } from "~/components/route-error";
import { SearchResults } from "~/components/search-results";
import { site } from "~/content/site";
import { fixtureSearchPhotos } from "~/dev/fixtures";
import { fixturesEnabled } from "~/lib/env.server";
import { dehydrated, publicQueryClient } from "~/lib/loader.server";
import {
  readSearchQuery,
  searchFailure,
  type SearchFailure,
} from "~/lib/search";

import type { Route } from "./+types/search";

export function ErrorBoundary() {
  return <RouteError />;
}

export const meta: Route.MetaFunction = ({ loaderData }) => [
  {
    title: loaderData?.query
      ? `Search: ${loaderData.query} — ${site.name}`
      : `Search — ${site.name}`,
  },
  {
    name: "description",
    content: "Search the whole photographic archive in your own language.",
  },
  { property: "og:title", content: `Search — ${site.name}` },
  { property: "og:type", content: "website" },
  { name: "robots", content: "index, follow" },
];

export async function loader({ request }: Route.LoaderArgs) {
  const { query, redirectTo } = readSearchQuery(new URL(request.url));
  if (redirectTo) {
    throw redirect(redirectTo);
  }

  const queryClient = publicQueryClient();
  const params = { q: query };
  let failure: SearchFailure | null = null;

  if (query) {
    if (fixturesEnabled()) {
      queryClient.setQueryData(
        getSearchPhotosQueryKey(params),
        fixtureSearchPhotos(query),
      );
    } else {
      try {
        await queryClient.fetchQuery(
          getSearchPhotosQueryOptions(params, { query: { retry: false } }),
        );
      } catch (error) {
        failure = searchFailure(error);
        if (!failure) {
          throw error;
        }
      }
    }
  }

  return {
    dehydratedState: dehydrated(queryClient),
    query,
    failure,
  };
}

export default function Search() {
  const { dehydratedState, query, failure } = useLoaderData<typeof loader>();

  return (
    <HydrationBoundary state={dehydratedState}>
      <SearchContent query={query} serverFailure={failure} />
    </HydrationBoundary>
  );
}

function SearchContent({
  query,
  serverFailure,
}: {
  query: string;
  serverFailure: SearchFailure | null;
}) {
  const {
    data: photos,
    error,
    isError,
  } = useSearchPhotos(
    { q: query },
    {
      query: {
        enabled: Boolean(query) && !serverFailure,
        retry: false,
      },
    },
  );
  const failure = serverFailure ?? searchFailure(error);

  return (
    <section className="mx-auto max-w-6xl px-5 py-16">
      <p className="text-xs tracking-[0.2em] text-muted-foreground uppercase">
        Whole-archive discovery
      </p>
      <h1 className="mt-3 font-heading text-5xl tracking-tight">Search</h1>
      <p id="search-help" className="mt-4 max-w-2xl text-muted-foreground">
        Describe a scene, subject, or mood in your own language. The closest
        available photographs from every collection appear first.
      </p>

      <Form
        action="/search"
        method="get"
        role="search"
        className="mt-8 max-w-2xl"
      >
        <label htmlFor="search-query" className="block text-sm font-medium">
          Search the archive
        </label>
        <div className="mt-2 flex flex-col gap-3 sm:flex-row">
          <input
            key={query}
            id="search-query"
            name="q"
            type="search"
            defaultValue={query}
            aria-describedby="search-help"
            autoComplete="off"
            className="min-w-0 flex-1 border border-rule bg-bg px-3 py-2 text-base outline-none focus-visible:ring-2 focus-visible:ring-accent"
          />
          <button
            type="submit"
            className="border border-rule bg-surface px-5 py-2 text-sm hover:border-accent focus-visible:outline-2 focus-visible:outline-offset-2 focus-visible:outline-accent"
          >
            Search
          </button>
        </div>
      </Form>

      {!query ? (
        <div className="mt-10 border-y border-rule py-10">
          <h2 className="font-heading text-2xl tracking-tight">
            What would you like to find?
          </h2>
          <p className="mt-3 max-w-xl text-muted-foreground">
            Enter at least two letters or numbers above. You can search in any
            language supported by the archive&apos;s embedding provider.
          </p>
        </div>
      ) : failure || isError ? (
        <SearchError failure={failure} />
      ) : !photos ? (
        <p role="status" className="mt-10 text-muted-foreground">
          Searching the archive…
        </p>
      ) : (
        <SearchResults photos={photos} />
      )}
    </section>
  );
}

function SearchError({ failure }: { failure: SearchFailure | null }) {
  if (failure === "validation") {
    return (
      <div role="alert" className="mt-10 border-y border-rule py-10">
        <h2 className="font-heading text-2xl tracking-tight">
          Please check your search
        </h2>
        <p className="mt-3 max-w-xl text-muted-foreground">
          Enter at least two letters or numbers, and shorten a very long query,
          then submit the form again.
        </p>
      </div>
    );
  }

  if (failure === "unavailable") {
    return (
      <div role="alert" className="mt-10 border-y border-rule py-10">
        <h2 className="font-heading text-2xl tracking-tight">
          Search is temporarily unavailable
        </h2>
        <p className="mt-3 max-w-xl text-muted-foreground">
          The search provider is busy or unavailable. Your query is preserved;
          please submit the form again shortly.
        </p>
      </div>
    );
  }

  return (
    <div role="alert" className="mt-10 border-y border-rule py-10">
      <h2 className="font-heading text-2xl tracking-tight">
        Search could not be loaded
      </h2>
      <p className="mt-3 max-w-xl text-muted-foreground">
        Your query is preserved. Please submit the form again.
      </p>
    </div>
  );
}
