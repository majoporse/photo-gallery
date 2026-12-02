import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { describe, expect, it, vi } from "vitest";
import { SearchResults } from "./search-results";

vi.mock("./photo-card", () => ({ PhotoCard: () => null }));

describe("SearchResults", () => {
  it("presents an empty archive without calling it unavailable", () => {
    const html = renderToStaticMarkup(
      createElement(SearchResults, { photos: [] }),
    );

    expect(html).toContain("No searchable photographs yet");
    expect(html).toContain('role="status"');
    expect(html).not.toContain("unavailable");
    expect(html).not.toContain("closest first");
  });
});
