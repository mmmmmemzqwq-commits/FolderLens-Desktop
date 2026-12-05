import type { OptimizerContextPreview, OptimizerAttachment } from "./ai-protocol.ts";

type Section = {
  header: string;
  overview: { prefix: string; label: string };
  rows: { prefix: string; label: (count: number) => string }[];
};

const sections: Record<OptimizerAttachment, Section> = {
  disk: {
    header: "[磁盘占用摘要]", overview: { prefix: "扫描根目录=", label: "扫描位置与磁盘容量" },
    rows: [
      { prefix: "最大子项 名称=", label: n => n + " 个较大的项目" },
      { prefix: "对比增长项 名称=", label: n => n + " 个对比增长项" },
    ],
  },
  startup: {
    header: "[开机启动摘要]", overview: { prefix: "总数=", label: "启动项数量与状态" },
    rows: [{ prefix: "已开启项 名称=", label: n => n + " 个已开启项的名称及来源" }],
  },
  apps: {
    header: "[软件列表摘要]", overview: { prefix: "总数=", label: "登记的软件数量" },
    rows: [{ prefix: "软件 名称=", label: n => n + " 个软件的名称与登记大小" }],
  },
  network: {
    header: "[网络占用摘要]", overview: { prefix: "采样模式=", label: "采样方式与整机网络速率" },
    rows: [{ prefix: "活跃进程 名称=", label: n => n + " 个活跃进程及连接数" }],
  },
  system: {
    header: "[基础系统概况]", overview: { prefix: "Windows=", label: "Windows 版本与硬件概况" },
    rows: [{ prefix: "固定盘 ", label: n => n + " 个固定盘剩余占比" }],
  },
};
const trimmed = "[部分条目超过长度限制，未附带]";

// Recognize only structural lines of the validated preview's module set. Values
// are never extracted, displayed here, or used to create another attachment.
export function describeOptimizerContext({ attachments, text }: OptimizerContextPreview) {
  const byHeader = new Map(attachments.map(module => [sections[module].header, { module, lines: [] as string[] }]));
  let active: { lines: string[] } | undefined;
  let truncated = false;
  for (const line of text.split("\n")) {
    if (active && line === trimmed) truncated = true;
    if (line.startsWith("[") && line.endsWith("]")) active = byHeader.get(line);
    else if (active) active.lines.push(line);
  }
  const items = Array.from(byHeader.values(), ({ module, lines }) => {
    const { overview, rows } = sections[module];
    const contents = lines.some(line => line.startsWith(overview.prefix)) ? [overview.label] : [];
    for (const row of rows) {
      const count = lines.filter(line => line.startsWith(row.prefix)).length;
      if (count) contents.push(row.label(count));
    }
    return { module, contents };
  });
  return { items, truncated };
}
