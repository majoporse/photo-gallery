import { expect, test } from "@playwright/test";

// Runs before the visitor/admin suites that provision Photos, against the E2E
// stack whose demo seeder is deliberately disabled.
test("a genuinely empty archive has a useful search state", async ({
  page,
  request,
}) => {
  const response = await request.get("/search?q=forest");

  expect(response.status()).toBe(200);
  const html = await response.text();
  expect(html).toContain("No searchable photographs yet");
  expect(html).not.toContain("temporarily unavailable");

  await page.goto("/search?q=forest");
  await expect(
    page.getByRole("status").filter({ hasText: "No searchable photographs yet" }),
  ).toBeVisible();
  await expect(
    page.getByRole("heading", { name: "Search is temporarily unavailable" }),
  ).toHaveCount(0);
});
