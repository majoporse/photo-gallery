import type { RefObject } from "react";

interface SkipIntroButtonProps {
  track: RefObject<HTMLElement | null>;
}

/**
 * Jumps the window past the intro track. Pointer-down is stopped so the
 * desktop stage's drag-to-scroll never sees the press.
 */
export function SkipIntroButton({ track }: SkipIntroButtonProps) {
  return (
    <button
      type="button"
      onPointerDown={(event) => event.stopPropagation()}
      onClick={() => {
        const section = track.current;
        if (!section) {
          return;
        }

        const end =
          section.getBoundingClientRect().top +
          window.scrollY +
          section.offsetHeight;
        window.scrollTo(0, end);
      }}
      className="absolute right-5 bottom-6 z-30 cursor-pointer border border-rule bg-bg px-3 py-2 text-xs tracking-[0.2em] text-muted-foreground uppercase transition-colors hover:border-accent hover:text-fg focus-visible:outline-2 focus-visible:outline-offset-4 focus-visible:outline-accent"
    >
      Skip intro
    </button>
  );
}
