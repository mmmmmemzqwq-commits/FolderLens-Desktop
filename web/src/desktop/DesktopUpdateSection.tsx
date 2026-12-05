import { useEffect, useRef, useState } from "react";
import { cn } from "@/lib/utils";
import { hostErrorMessage, type DesktopBridge } from "./bridge";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import type { UpdateResult } from "./update-protocol";

export function DesktopUpdateSection({ bridge }: { bridge: DesktopBridge }) {
  const active = useRef<{ abandon: () => void } | null>(null);
  const [pending, setPending] = useState<"check" | "open" | null>(null);
  const [result, setResult] = useState<UpdateResult | null>(null);
  const [feedback, setFeedback] = useState<{ text: string; error?: boolean } | null>(null);

  useEffect(() => () => {
    const ticket = active.current;
    active.current = null;
    ticket?.abandon();
  }, [bridge]);

  async function check() {
    if (active.current) return;
    const ticket = bridge.request("settings.update.check", {});
    active.current = ticket;
    setResult(null);
    setFeedback(null);
    setPending("check");
    try {
      const next = await ticket.result;
      if (active.current === ticket) setResult(next);
    } catch (error) {
      if (active.current === ticket) setFeedback({ text: hostErrorMessage(error), error: true });
    } finally {
      if (active.current === ticket) { active.current = null; setPending(null); }
    }
  }

  async function open() {
    if (active.current || !result?.canOpenReleasePage) return;
    const ticket = bridge.request("settings.update.openReleasePage", {});
    active.current = ticket;
    setFeedback(null);
    setPending("open");
    try {
      await ticket.result;
      if (active.current === ticket) setFeedback({ text: "已请求在默认浏览器打开。" });
    } catch (error) {
      if (active.current === ticket) setFeedback({ text: hostErrorMessage(error), error: true });
    } finally {
      if (active.current === ticket) { active.current = null; setPending(null); }
    }
  }

  const status = pending === "check" ? "正在检查更新…" : feedback?.text ??
    (result?.state === "unconfigured" ? "未配置更新源" : result?.state === "current" ? "已是最新版本" :
      result?.state === "available" ? "发现新版本" : null);

  return (
    <section aria-labelledby="update-heading" className={cn("mb-5 border-b pb-4", sectionBorder)}>
      <div className="flex flex-wrap items-center gap-x-3 gap-y-2">
        <h2 id="update-heading" className="mr-auto text-sm font-semibold">软件更新</h2>
        <button type="button" className={secondaryButton} data-testid="update-check" disabled={pending !== null}
          onClick={() => void check()}>检查更新</button>
      </div>
      <p role="status" data-testid="update-status" className={cn("ai-text text-sm", status && "mt-2",
        feedback?.error ? "text-red-700 dark:text-red-300" : mutedText)}>{status}</p>
      {result && <p data-testid="update-version" className={cn("text-xs", mutedText)}>
        当前版本 <bdi dir="ltr">{result.currentVersion}</bdi>
        {result.state === "available" && <> · 新版本 <bdi dir="ltr">{result.latestVersion}</bdi></>}
      </p>}
      {result?.state === "available" && result.notes && (
        <p data-testid="update-notes" dir="auto" className="ai-text ai-context-text my-2 max-h-40 overflow-auto text-sm" tabIndex={0}>{result.notes}</p>
      )}
      {result?.canOpenReleasePage && (
        <button type="button" className={cn(secondaryButton, "mt-2")} data-testid="update-open-release"
          disabled={pending !== null} onClick={() => void open()}>打开官方发布页</button>
      )}
    </section>
  );
}
