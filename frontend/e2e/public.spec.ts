import { expect, test, type APIRequestContext } from "@playwright/test";
import {
  adminApi,
  createCollection,
  deleteCollection,
  uniqueSlug,
  uploadPhoto,
  type TestCollection,
  type TestPhoto,
} from "./helpers";

test.describe("visitor", () => {
  let api: APIRequestContext;
  let collection: TestCollection;
  let first: TestPhoto;
  let second: TestPhoto;

  test.beforeAll(async () => {
    api = await adminApi();
    collection = await createCollection(
      api,
      uniqueSlug("e2e-public"),
      "E2E Public",
    );
    first = await uploadPhoto(api, collection, "first.jpg");
    second = await uploadPhoto(api, collection, "second.jpg");
  });

  test.afterAll(async () => {
    await deleteCollection(api, collection.id);
    await api.dispose();
  });

  test("grid renders pictures and the lightbox is keyboard operable", async ({
    page,
  }) => {
    await page.goto(`/collections/${collection.slug}`);

    await expect(page.getByRole("heading", { level: 1 })).toContainText(
      "E2E Public",
    );
    await expect(page.locator("picture")).toHaveCount(2);

    const tile = page.locator(`#photo-tile-${first.id}`);
    await expect(tile).toBeVisible();
    await tile.click();

    const lightbox = page.locator(".yarl__root");
    await expect(lightbox).toBeVisible();

    await page.keyboard.press("ArrowRight");
    await page.keyboard.press("Escape");

    await expect(lightbox).toBeHidden();
    await expect(tile).toBeFocused();
  });

  test("photo page is server-rendered with social metadata", async ({
    request,
  }) => {
    const response = await request.get(`/photos/${first.id}`);

    expect(response.status()).toBe(200);
    const html = await response.text();
    expect(html).toContain('property="og:image"');
    expect(html).toContain('"@type":"ImageObject"');
    expect(html).toContain("<picture");
    expect(html).toContain("More like this");
  });

  test("Unicode search is server-rendered and keyboard operable", async ({
    page,
    request,
  }) => {
    const rawQuery = "  Modré more 🌊  ";
    const query = rawQuery.trim();
    const response = await request.get(
      `/search?${new URLSearchParams({ q: rawQuery })}`,
    );

    expect(response.status()).toBe(200);
    expect(new URL(response.url()).searchParams.get("q")).toBe(query);
    const html = await response.text();
    expect(html).toContain('role="search"');
    expect(html).toContain(`id="photo-tile-${first.id}"`);
    expect(html).toContain(query);

    await page.goto("/collections");
    const searchLink = page.getByRole("link", {
      name: "Search",
      exact: true,
    });
    await searchLink.focus();
    await expect(searchLink).toBeFocused();
    await page.keyboard.press("Enter");

    const input = page.getByRole("searchbox", { name: "Search the archive" });
    await expect(
      page.getByRole("heading", { name: "What would you like to find?" }),
    ).toBeVisible();
    await input.fill(rawQuery);
    await input.press("Enter");

    await expect(page).toHaveURL(
      (url) =>
        url.pathname === "/search" && url.searchParams.get("q") === query,
    );
    await expect(input).toHaveValue(query);

    const result = page.locator(`#photo-tile-${first.id}`);
    await expect(result).toBeVisible();
    await result.focus();
    await expect(result).toBeFocused();
    await page.keyboard.press("Enter");
    await expect(page).toHaveURL(new RegExp(`/photos/${first.id}$`));
    await expect(page.locator("main h1")).toBeVisible();
  });

  test("validation and provider failure are not presented as empty results", async ({
    page,
  }) => {
    await page.goto("/search?q=x");
    await expect(
      page.getByRole("heading", { name: "Please check your search" }),
    ).toBeVisible();
    await expect(page.getByText("No searchable photographs yet")).toHaveCount(
      0,
    );

    await page.goto("/search?q=provider-unavailable");
    await expect(
      page.getByRole("heading", {
        name: "Search is temporarily unavailable",
      }),
    ).toBeVisible();
    await expect(page.getByText("No searchable photographs yet")).toHaveCount(
      0,
    );
    await expect(
      page.getByRole("searchbox", { name: "Search the archive" }),
    ).toHaveValue("provider-unavailable");
  });

  test("More like this navigates without offering the current photo", async ({
    page,
  }) => {
    await page.goto(`/photos/${first.id}`);

    const section = page.getByRole("region", { name: "More like this" });
    await expect(
      section.getByRole("heading", { name: "More like this" }),
    ).toBeVisible();
    await expect(section.locator(`#photo-tile-${first.id}`)).toHaveCount(0);

    const related = section.locator(`#photo-tile-${second.id}`);
    await expect(related).toBeVisible();
    await related.focus();
    await page.keyboard.press("Enter");

    await expect(page).toHaveURL(new RegExp(`/photos/${second.id}$`));
    await expect(page.locator("main h1")).toBeVisible();
  });
});
