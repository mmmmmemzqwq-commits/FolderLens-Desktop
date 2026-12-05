import { NOVICE_HINT_NOTICE, type NoviceHint as Hint } from "./novice-hints";

export function NoviceHint({ hint }: { hint: Hint }) {
  return (
    <section data-testid="novice-hint" aria-label="常见项释义"
      className="rounded-lg border border-slate-200 bg-white px-2.5 py-2 text-xs leading-relaxed dark:border-slate-700 dark:bg-slate-900/55">
      <p className="font-semibold">{hint.title}</p>
      <p className="mt-0.5">{hint.description}</p>
      <p>{hint.caution}</p>
      <p className="mt-1 text-[#526074] dark:text-slate-400">{NOVICE_HINT_NOTICE}</p>
    </section>
  );
}
