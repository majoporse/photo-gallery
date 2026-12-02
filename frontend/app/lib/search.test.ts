import { describe, expect, it } from "vitest";
import { ApiError } from "../api/http";
import { readSearchQuery, searchFailure } from "./search";

describe("readSearchQuery", () => {
  it("trims Unicode and redirects to its canonical URL before searching", () => {
    const raw = "  Modré more 🌊  ";
    const params = new URLSearchParams({ q: raw });
    const result = readSearchQuery(
      new URL(`https://gallery.test/search?${params}`),
    );
    const canonical = new URL(result.redirectTo!, "https://gallery.test");

    expect(result.query).toBe(raw.trim());
    expect(canonical.searchParams.get("q")).toBe(raw.trim());
    expect(readSearchQuery(canonical).redirectTo).toBeNull();
  });

  it("does not issue an API search for a blank query", () => {
    const result = readSearchQuery(
      new URL("https://gallery.test/search?q=%20%20"),
    );

    expect(result.query).toBe("");
    expect(result.redirectTo).toBe("/search");
    expect(
      readSearchQuery(new URL("https://gallery.test/search")),
    ).toEqual({ query: "", redirectTo: null });
  });
});

describe("searchFailure", () => {
  it("distinguishes validation from provider unavailability", () => {
    expect(searchFailure(new ApiError(400, "Invalid"))).toBe("validation");
    expect(searchFailure(new ApiError(429, "Busy"))).toBe("unavailable");
    expect(searchFailure(new ApiError(503, "Unavailable"))).toBe(
      "unavailable",
    );
  });

  it("leaves unexpected failures to the route error convention", () => {
    expect(searchFailure(new ApiError(500, "Broken"))).toBeNull();
    expect(searchFailure(new Error("Offline"))).toBeNull();
    expect(searchFailure(undefined)).toBeNull();
  });
});
