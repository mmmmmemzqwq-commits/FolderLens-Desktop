import type { ReactNode } from "react";

type Line =
  | { type: "blank" }
  | { type: "fence"; marker: string }
  | { type: "heading"; level: number; text: string }
  | { type: "ordered"; start: number; text: string }
  | { type: "bullet" | "quote" | "text"; text: string };

function classify(line: string): Line {
  if (!line.trim()) return { type: "blank" };
  const fence = /^ {0,3}(`{3,}|~{3,})/.exec(line);
  if (fence) return { type: "fence", marker: fence[1] };
  const heading = /^ {0,3}(#{1,3})[ \t]+(.+?)\s*$/.exec(line);
  if (heading) return { type: "heading", level: heading[1].length, text: heading[2] };
  const ordered = /^ {0,3}(\d{1,9})[.)][ \t]+(.+)$/.exec(line);
  if (ordered) return { type: "ordered", start: Number(ordered[1]), text: ordered[2] };
  const bullet = /^ {0,3}[-*+][ \t]+(.+)$/.exec(line);
  if (bullet) return { type: "bullet", text: bullet[1] };
  const quote = /^ {0,3}>[ \t]?(.*)$/.exec(line);
  return quote ? { type: "quote", text: quote[1] } : { type: "text", text: line };
}

function inline(text: string, depth = 0): ReactNode {
  if (depth >= 2) return text;
  // Images, links and tags are text tokens. No input is used as an element type, URL or HTML.
  const pattern = /(!?\[[^\]\n]*\]\([^\n)]*\)|<[^>\n]*>)|`([^`\n]+)`|\*\*([^\n]+?)\*\*|__([^\n]+?)__|\*([^*\n]+)\*|\b_([^_\n]+)_\b/g;
  const nodes: ReactNode[] = [];
  let position = 0;
  for (const token of text.matchAll(pattern)) {
    const at = token.index;
    if (at > position) nodes.push(text.slice(position, at));
    if (token[1] !== undefined) nodes.push(token[1]);
    else if (token[2] !== undefined) nodes.push(<code key={at}>{token[2]}</code>);
    else if (token[3] !== undefined || token[4] !== undefined) {
      nodes.push(<strong key={at}>{inline(token[3] ?? token[4], depth + 1)}</strong>);
    } else nodes.push(<em key={at}>{inline(token[5] ?? token[6], depth + 1)}</em>);
    position = at + token[0].length;
  }
  if (position < text.length) nodes.push(text.slice(position));
  return nodes;
}

export function OptimizerMarkdown({ text }: { text: string }) {
  const lines = text.split(/\r\n?|\n/);
  const classified = lines.map(classify);
  const blocks: ReactNode[] = [];
  for (let i = 0; i < lines.length;) {
    const key = i;
    const current = classified[i++];
    switch (current.type) {
      case "blank":
        break;
      case "fence": {
        // Fenced code isn't supported. Display it verbatim, including its delimiters.
        while (i < lines.length) {
          const marker = /^ {0,3}(`{3,}|~{3,})[ \t]*$/.exec(lines[i++])?.[1];
          if (marker?.[0] === current.marker[0] && marker.length >= current.marker.length) break;
        }
        blocks.push(<p key={key}>{lines.slice(key, i).join("\n")}</p>);
        break;
      }
      case "heading": {
        const title = inline(current.text);
        if (current.level === 1) blocks.push(<h1 key={key}>{title}</h1>);
        else if (current.level === 2) blocks.push(<h2 key={key}>{title}</h2>);
        else blocks.push(<h3 key={key}>{title}</h3>);
        break;
      }
      case "ordered":
      case "bullet":
      case "quote":
      case "text": {
        const contents = [current.text];
        for (; i < classified.length; i++) {
          const next = classified[i];
          if (next.type !== current.type) break;
          contents.push(next.text);
        }
        if (current.type === "ordered" || current.type === "bullet") {
          const items = contents.map((item, index) => <li key={index}>{inline(item)}</li>);
          blocks.push(current.type === "ordered"
            ? <ol key={key} start={current.start}>{items}</ol>
            : <ul key={key}>{items}</ul>);
        } else {
          const content = inline(contents.join("\n"));
          blocks.push(current.type === "quote" ? <blockquote key={key}>{content}</blockquote> : <p key={key}>{content}</p>);
        }
        break;
      }
    }
  }
  return <div className="ai-markdown">{blocks}</div>;
}
