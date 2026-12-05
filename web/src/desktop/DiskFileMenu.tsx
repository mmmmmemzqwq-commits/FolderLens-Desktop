import { useLayoutEffect, useRef } from "react";
import { createPortal } from "react-dom";
import { ClipboardPaste, Copy, LocateFixed, Scissors, Trash2 } from "lucide-react";
import { cn } from "@/lib/utils";
import type { DiskAnalysis, DiskRow } from "./bridge";
import { canActOnRow, type DiskFileAction } from "./useDiskFileActions";

export type MenuTarget<Row = DiskRow> = {
  row: Row;
  trigger: HTMLButtonElement;
  source: "row" | "details";
  point?: { x: number; y: number };
};
const choices = [
  { name: "复制", action: "copy", icon: Copy },
  { name: "剪切", action: "cut", icon: Scissors },
  { name: "粘贴到当前目录", action: "paste", icon: ClipboardPaste },
  { name: "移入回收站…", action: "recycle", icon: Trash2 },
] as const;

type SharedMenu = {
  id: string;
  disabled: boolean;
  onDismiss: (restoreFocus: boolean) => void;
};
type TopFile = DiskAnalysis["topFiles"][number];

export function DiskFileMenu(props: SharedMenu & (
    { locateOnly: true; target: MenuTarget<TopFile>; onLocate: (row: TopFile) => void } |
    { locateOnly?: false; target: MenuTarget; canPaste: boolean; onAction: (action: DiskFileAction, row: DiskRow) => void }
  )) {
  const { id, target, disabled, onDismiss } = props;
  const ref = useRef<HTMLDivElement>(null);
  useLayoutEffect(() => {
    const menu = ref.current;
    if (!menu) return;
    const fit = () => {
      const margin = 8;
      const anchor = target.trigger.getBoundingClientRect();
      const x = target.point?.x ?? anchor.left;
      const y = target.point?.y ?? anchor.bottom + 4;
      const { width, height } = menu.getBoundingClientRect();
      const top = !target.point && y + height > window.innerHeight - margin ? anchor.top - height - 4 : y;
      menu.style.left = Math.max(margin, Math.min(x, window.innerWidth - margin - width)) + "px";
      menu.style.top = Math.max(margin, Math.min(top, window.innerHeight - margin - height)) + "px";
    };
    fit();
    menu.querySelector<HTMLButtonElement>("[role=menuitem]")?.focus({ preventScroll: true });
    const outside = (event: PointerEvent) => {
      if (!(event.target instanceof Node) || menu.contains(event.target)) return;
      if (target.source === "details" && target.trigger.contains(event.target)) return;
      onDismiss(false);
    };
    const focusOutside = (event: FocusEvent) => {
      if (!(event.target instanceof Node) || menu.contains(event.target)) return;
      // Native click focuses the anchor before its onClick can toggle the menu.
      if (target.source === "details" && target.trigger.contains(event.target)) return;
      onDismiss(false);
    };
    document.addEventListener("pointerdown", outside, true);
    document.addEventListener("focusin", focusOutside);
    window.addEventListener("resize", fit);
    return () => {
      document.removeEventListener("pointerdown", outside, true);
      document.removeEventListener("focusin", focusOutside);
      window.removeEventListener("resize", fit);
    };
  }, [onDismiss, target]);

  return createPortal(
    <div
      id={id} ref={ref} role="menu" aria-label={props.locateOnly ? "大文件操作" : "次要文件操作"}
      data-testid={props.locateOnly ? "disk-top-menu" : "disk-file-menu"}
      className="fixed z-[45] w-52 overflow-auto rounded-lg border border-[#cbd5e1] bg-white p-1 shadow-lg dark:border-slate-600 dark:bg-slate-800"
      style={{ maxHeight: "calc(100dvh - 16px)", maxWidth: "calc(100vw - 16px)" }}
      onContextMenu={event => event.preventDefault()}
      onKeyDown={event => {
        if (event.key === "Escape" || event.key === "Tab") {
          if (event.key === "Escape") event.preventDefault();
          event.stopPropagation();
          onDismiss(true);
          return;
        }
        if (!["ArrowDown", "ArrowUp", "Home", "End"].includes(event.key)) return;
        event.preventDefault();
        const items = Array.from(event.currentTarget.querySelectorAll<HTMLButtonElement>("[role=menuitem]"));
        const index = items.indexOf(document.activeElement as HTMLButtonElement);
        const move = event.key === "ArrowDown" ? index + 1 : index - 1;
        const next = event.key === "Home" ? 0 : event.key === "End" ? items.length - 1 : (move + items.length) % items.length;
        items[next]?.focus();
      }}
    >
      {props.locateOnly ? (
        <button type="button" role="menuitem" tabIndex={-1} data-testid="disk-top-menu-locate"
          aria-disabled={disabled || !props.target.row.canLocate || undefined}
          className="flex min-h-8 w-full items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-xs text-[#1e293b] hover:bg-slate-100 aria-disabled:opacity-55 dark:text-slate-100 dark:hover:bg-slate-700"
          onClick={() => { if (!disabled && props.target.row.canLocate) props.onLocate(props.target.row); }}>
          <LocateFixed aria-hidden="true" className="size-3.5 shrink-0" />查看所在位置
        </button>
      ) : choices.map(({ name, action, icon: Icon }) => {
        const unavailable = disabled || (action === "paste" ? !props.canPaste : !canActOnRow(props.target.row));
        return (
          <div key={action} role="none">
            {action === "recycle" && <div role="separator" className="my-1 border-t border-slate-200 dark:border-slate-700" />}
            <button
              type="button" role="menuitem" tabIndex={-1} aria-disabled={unavailable || undefined}
              data-testid={"disk-file-" + action}
              title={unavailable && !disabled ? (action === "paste" ? "先在本窗口复制或剪切项目" : "无法核验此项目") : undefined}
              className={cn(
                "flex min-h-8 w-full items-center gap-2 rounded-md px-2.5 py-1.5 text-left text-xs aria-disabled:cursor-default aria-disabled:opacity-55",
                action === "recycle" ? "text-[#b91c1c] hover:bg-red-50 dark:text-red-300 dark:hover:bg-red-950/40" :
                  "text-[#1e293b] hover:bg-slate-100 dark:text-slate-100 dark:hover:bg-slate-700",
              )}
              onClick={() => { if (!unavailable) props.onAction(action, props.target.row); }}
            >
              <Icon aria-hidden="true" className="size-3.5 shrink-0" />{name}
            </button>
          </div>
        );
      })}
    </div>,
    document.body,
  );
}
