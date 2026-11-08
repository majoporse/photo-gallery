import { Link } from "react-router";
import { site } from "~/content/site";

export function SiteFooter() {
  return (
    <footer className="mt-24 border-t border-rule">
      <div className="mx-auto max-w-6xl px-5 py-8 text-sm text-muted-foreground">
        <p className="sm:text-right">
          <Link
            to="/about"
            className="hover:text-fg focus-visible:outline-2 focus-visible:outline-offset-4 focus-visible:outline-accent"
          >
            {site.name}
          </Link>
        </p>
      </div>
    </footer>
  );
}
