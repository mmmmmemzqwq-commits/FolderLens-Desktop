import { useId, useLayoutEffect, useRef, type ReactNode } from "react";
import { X } from "lucide-react";
import { cn } from "@/lib/utils";
import { LiquidGlass } from "@/components/ui/liquid-glass";

export type ConfirmDialogProps = {
  open: boolean;
  title: string;
  subtitle?: string;
  children: ReactNode;
  confirmLabel: string;
  cancelLabel?: string;
  tone?: "primary" | "warning" | "danger";
  /** Defaults to true so risky actions always place keyboard focus on Cancel */
  defaultFocusCancel?: boolean;
  confirmDisabled?: boolean;
  onConfirm: () => void;
  onCancel: () => void;
};

function tabStops(dialog: HTMLElement) {
  return Array.from(dialog.querySelectorAll<HTMLElement>(
    'button, a[href], input, select, textarea, details > summary:first-of-type, [contenteditable="true"], [tabindex]',
  )).filter((element) =>
    (element.tabIndex >= 0 || element.matches("summary")) && !element.matches(":disabled") &&
    !element.closest("[inert]") && element.getClientRects().length > 0 &&
    getComputedStyle(element).visibility === "visible",
  );
}

export function ConfirmDialog({
  open,
  title,
  subtitle,
  children,
  confirmLabel,
  cancelLabel = "取消",
  tone = "primary",
  defaultFocusCancel = true,
  confirmDisabled = false,
  onConfirm,
  onCancel,
}: ConfirmDialogProps) {
  const titleId = useId();
  const dialogRef = useRef<HTMLDivElement>(null);
  const cancelBtnRef = useRef<HTMLButtonElement>(null);
  const confirmBtnRef = useRef<HTMLButtonElement>(null);
  const cancel = useRef(onCancel);

  useLayoutEffect(() => { cancel.current = onCancel; }, [onCancel]);
  useLayoutEffect(() => {
    if (!open) return;
    const dialog = dialogRef.current;
    if (!dialog) return;
    const doc = dialog.ownerDocument;
    const trigger = doc.activeElement instanceof HTMLElement ? doc.activeElement : null;
    const focusInitial = () => {
      const preferred = defaultFocusCancel || confirmBtnRef.current?.disabled
        ? cancelBtnRef.current
        : confirmBtnRef.current;
      (preferred ?? dialog).focus();
    };
    focusInitial();

    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        e.preventDefault();
        e.stopPropagation();
        cancel.current();
      }
      if (e.key !== "Tab") return;
      const stops = tabStops(dialog);
      const first = stops[0];
      const last = stops.at(-1);
      const active = doc.activeElement;
      if (!stops.includes(active as HTMLElement) || active === (e.shiftKey ? first : last)) {
        e.preventDefault();
        ((e.shiftKey ? last : first) ?? dialog).focus();
      }
    };
    const keepFocusInside = (e: FocusEvent) => {
      if (e.target instanceof Node && !dialog.contains(e.target)) focusInitial();
    };
    doc.addEventListener("keydown", onKeyDown, true);
    doc.addEventListener("focusin", keepFocusInside);
    return () => {
      doc.removeEventListener("keydown", onKeyDown, true);
      doc.removeEventListener("focusin", keepFocusInside);
      if (trigger?.isConnected && (doc.activeElement === doc.body || dialog.contains(doc.activeElement))) {
        trigger.focus({ preventScroll: true });
      }
    };
  }, [open, defaultFocusCancel]);

  if (!open) return null;

  const confirmClass =
    tone === "danger"
      ? "bg-[#b91c1c] text-white hover:bg-[#991b1b] disabled:bg-red-300 dark:disabled:bg-red-900/50"
      : tone === "warning"
        ? "bg-[#b45309] text-white hover:bg-[#92400e] disabled:bg-amber-300"
        : "bg-[#0f62fe] text-white hover:bg-[#0b53d6] disabled:bg-blue-300";

  return (
    <div
      ref={dialogRef}
      className="fixed inset-0 z-50 flex items-center justify-center bg-slate-950/45 p-4 backdrop-blur-[2px]"
      role="dialog"
      tabIndex={-1}
      aria-modal="true"
      aria-labelledby={titleId}
      onMouseDown={(e) => {
        if (e.target === e.currentTarget) onCancel();
      }}
    >
      <div className="flex max-h-[88vh] w-full max-w-lg flex-col overflow-hidden rounded-xl border border-[#d6dde8] bg-white shadow-2xl dark:border-[#2e3848] dark:bg-[#1a202c]">
        {/* Header with subtle LiquidGlass surface badge */}
        <div className="relative flex items-start justify-between gap-3 border-b border-[#e5eaf2] bg-[#f7f9fc] px-5 py-4 dark:border-[#283141] dark:bg-[#151a24]">
          <div className="min-w-0">
            <div className="flex items-center gap-2">
              <LiquidGlass
                radius={999}
                scale={18}
                aberration={3}
                bevelDepth={8}
                frost={0.3}
                tint={0.22}
                className="inline-flex h-5 shrink-0 items-center border border-slate-300/70 px-2 text-[11px] font-medium text-[#334155] dark:border-slate-600/60 dark:text-slate-200"
              >
                FolderLens 确认
              </LiquidGlass>
              {subtitle ? (
                <span className="truncate text-xs text-[#526074] dark:text-slate-400">
                  {subtitle}
                </span>
              ) : null}
            </div>
            <h2
              id={titleId}
              className="mt-1.5 text-base font-semibold text-[#141923] dark:text-slate-100"
            >
              {title}
            </h2>
          </div>
          <button
            type="button"
            onClick={onCancel}
            aria-label="关闭对话框"
            className="rounded-md p-1.5 text-[#526074] hover:bg-slate-200/70 hover:text-[#141923] dark:text-slate-400 dark:hover:bg-slate-700/70 dark:hover:text-slate-100"
          >
            <X className="size-4" />
          </button>
        </div>

        {/* Scrollable body so 150% scaling always keeps action buttons reachable */}
        <div className="overflow-y-auto px-5 py-4 text-sm leading-relaxed text-[#273142] dark:text-slate-200">
          {children}
        </div>

        {/* Always-reachable footer */}
        <div className="flex flex-wrap items-center justify-end gap-2.5 border-t border-[#e5eaf2] bg-[#f9fafc] px-5 py-3.5 dark:border-[#283141] dark:bg-[#151a24]">
          <button
            ref={cancelBtnRef}
            type="button"
            onClick={onCancel}
            className="min-h-9 rounded-lg border border-[#cbd5e1] bg-white px-4 py-1.5 text-sm font-medium text-[#1e293b] hover:bg-slate-100 dark:border-slate-600 dark:bg-slate-800 dark:text-slate-100 dark:hover:bg-slate-700"
          >
            {cancelLabel}
          </button>
          <button
            ref={confirmBtnRef}
            type="button"
            disabled={confirmDisabled}
            onClick={onConfirm}
            className={cn(
              "min-h-9 rounded-lg px-4 py-1.5 text-sm font-medium transition-colors",
              confirmClass,
            )}
          >
            {confirmLabel}
          </button>
        </div>
      </div>
    </div>
  );
}
