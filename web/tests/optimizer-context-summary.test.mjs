import assert from "node:assert/strict";
import test from "node:test";
import { describeOptimizerContext } from "../src/desktop/optimizer-context-summary.ts";

test("diagnostic summary describes only fields present in selected module sections", () => {
  const text = [
    "[开机启动摘要]",
    "总数=12；已开启=2；已关闭=未知",
    '已开启项 名称="不在卡片复述的项"；发布者=未知',
    "[软件列表摘要]",
    "总数=19；质量=部分或有未知",
    '软件 名称="原文中的软件"；登记字节=未知',
    '软件 名称="另一个软件"；登记字节=42',
    "[部分条目超过长度限制，未附带]",
    "[网络占用摘要]",
    "采样模式=TCP 连接视图；整机上传字节/秒=未知",
    '活跃进程 名称="仅原文显示"；已建立 TCP=3',
    "[未选节]",
    '活跃进程 名称="不计入前一节"；已建立 TCP=3',
    "[基础系统概况]",
    "固定盘 C: 剩余容量=未知",
  ].join("\n");
  const summary = describeOptimizerContext({ attachments: ["startup", "apps", "network", "system"], text });
  assert.deepEqual(summary, {
    items: [
      { module: "startup", contents: ["启动项数量与状态", "1 个已开启项的名称及来源"] },
      { module: "apps", contents: ["登记的软件数量", "2 个软件的名称与登记大小"] },
      { module: "network", contents: ["采样方式与整机网络速率", "1 个活跃进程及连接数"] },
      { module: "system", contents: ["1 个固定盘剩余占比"] },
    ],
    truncated: true,
  });
  assert.doesNotMatch(JSON.stringify(summary), /只在原文|仅原文|原文中的软件|登记字节=42/);
});

test("unrecognized or unselected content never yields a field claim", () => {
  const text = [
    "最大子项 名称=游离行",
    "[软件列表摘要]",
    "扫描根目录=不属于磁盘节",
    "[部分条目超过长度限制，未附带]",
    "[磁盘占用摘要]",
    "这里没有已识别的字段",
  ].join("\n");
  assert.deepEqual(describeOptimizerContext({ attachments: ["disk"], text }), {
    items: [{ module: "disk", contents: [] }],
    truncated: false,
  });
});
