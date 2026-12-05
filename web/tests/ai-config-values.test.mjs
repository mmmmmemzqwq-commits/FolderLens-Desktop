import assert from "node:assert/strict";
import test from "node:test";
import { AI_PRESETS, normalizeAiBaseUrl, normalizeAiModel } from "../src/desktop/ai-config-values.ts";

test("AI presets recommend a cloud model and leave local providers blank", () => {
  assert.deepEqual(Object.fromEntries(AI_PRESETS.map(x => [x.id, x.defaultModel])), {
    deepseek: "deepseek-chat", openai: "gpt-4.1-mini", qwen: "qwen-plus", ollama: "", "lm-studio": "",
  });
});

test("HTTPS localhost aliases follow host eligibility without relaxing HTTP", () => {
  for (const host of ["localhost.", "[::ffff:127.0.0.1]"]) {
    assert.equal(normalizeAiBaseUrl("http://" + host + "/v1"), null);
    assert.equal(normalizeAiBaseUrl("https://" + host + "/v1")?.loopback, true);
  }
  assert.equal(normalizeAiBaseUrl("https://localhost.example.test/v1")?.loopback, false);
});

test("only the empty model bypasses the name check, never control characters", () => {
  assert.equal(normalizeAiModel(""), "");
  assert.equal(normalizeAiModel(" vendor/model:2 "), "vendor/model:2");
  for (const invalid of [" ", "vendor/model\n", "vendor/model\u0085", "\u0000", "x".repeat(201)]) {
    assert.equal(normalizeAiModel(invalid), null);
  }
});
