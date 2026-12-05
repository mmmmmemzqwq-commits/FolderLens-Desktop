import { useEffect, useRef, useState } from "react";
import { cn } from "@/lib/utils";
import { hostErrorMessage, type DesktopBridge } from "./bridge";
import { mutedText, secondaryButton, sectionBorder } from "./controls";
import { DesktopUpdateSection } from "./DesktopUpdateSection";
import type { SettingsAboutInfo } from "./settings-about-protocol";

export function DesktopAboutSection({ bridge }: { bridge: DesktopBridge }) {
  const openRequest = useRef<{ abandon: () => void } | null>(null);
  const [info, setInfo] = useState<SettingsAboutInfo | null>(null);
  const [loading, setLoading] = useState(true);
  const [opening, setOpening] = useState(false);
  const [feedback, setFeedback] = useState<{ message: string; error?: boolean } | null>(null);

  useEffect(() => {
    let disposed = false;
    const ticket = bridge.request("settings.about.get", {});
    void ticket.result.then(value => {
      if (!disposed) { setInfo(value); setLoading(false); }
    }, () => {
      if (!disposed) setLoading(false);
    });
    return () => {
      disposed = true;
      ticket.abandon();
      const request = openRequest.current;
      openRequest.current = null;
      request?.abandon();
    };
  }, [bridge]);

  async function openDataDirectory() {
    if (!info || openRequest.current) return;
    const ticket = bridge.request("settings.about.openDataDirectory", {});
    openRequest.current = ticket;
    setOpening(true);
    setFeedback(null);
    try {
      await ticket.result;
      if (openRequest.current === ticket) setFeedback({ message: "已请求在资源管理器中打开。" });
    } catch (error) {
      if (openRequest.current === ticket) setFeedback({ message: hostErrorMessage(error), error: true });
    } finally {
      if (openRequest.current === ticket) { openRequest.current = null; setOpening(false); }
    }
  }

  return (
    <section aria-labelledby="settings-about-heading" data-testid="settings-about" className={cn("mt-5 border-t pt-4", sectionBorder)}>
      <h2 id="settings-about-heading" className="mb-3 text-sm font-semibold">软件更新与关于</h2>
      <dl className="mb-4 grid grid-cols-[auto_minmax(0,1fr)] gap-x-3 gap-y-1.5 text-sm">
        <dt>当前版本</dt><dd data-testid="settings-current-version"><bdi dir="ltr">{info?.version ?? (loading ? "正在读取…" : "未知")}</bdi></dd>
        <dt>本机数据目录</dt><dd data-testid="settings-data-directory" className="ai-text">
          {info ? <code dir="ltr">{info.dataDirectory}</code> : loading ? "正在读取…" : "未知"}
        </dd>
      </dl>
      <div className="mb-4 flex flex-wrap items-center gap-2">
        <button type="button" className={secondaryButton} data-testid="settings-open-data-directory"
          disabled={!info || opening} onClick={() => void openDataDirectory()}>打开数据目录</button>
        <span role={feedback?.error ? "alert" : "status"} data-testid="settings-open-data-status"
          className={cn("ai-text text-sm", feedback?.error ? "text-red-700 dark:text-red-300" : mutedText)}>
          {opening ? "正在打开…" : feedback?.message}
        </span>
      </div>
      <DesktopUpdateSection bridge={bridge} />
      <p className={cn("text-sm leading-relaxed", mutedText)}>
        API Key 由 Windows 加密并保存在本机。诊断摘要默认不发送；AI 只给建议，不自动清理、卸载或修改启动项。
      </p>
    </section>
  );
}
