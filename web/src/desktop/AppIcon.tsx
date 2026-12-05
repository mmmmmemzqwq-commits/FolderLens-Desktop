import { useEffect, useRef, useState } from "react";
import { Package } from "lucide-react";

export function AppIcon({ value }: { value?: string }) {
  const canvas = useRef<HTMLCanvasElement>(null);
  const [painted, setPainted] = useState<string | null>(null);
  useEffect(() => {
    if (!value) return;
    let active = true;
    async function draw(encoded: string) {
      try {
        const png = Uint8Array.from(atob(encoded.slice("data:image/png;base64,".length)), char => char.charCodeAt(0));
        if (png.length < 24) return;
        const header = new DataView(png.buffer);
        const width = header.getUint32(16), height = header.getUint32(20);
        if (header.getUint32(0) !== 0x89504e47 || header.getUint32(4) !== 0x0d0a1a0a ||
          header.getUint32(12) !== 0x49484452 || width < 1 || height < 1 || width > 64 || height > 64) return;
        const image = await createImageBitmap(new Blob([png], { type: "image/png" }));
        try {
          if (!active) return;
          const target = canvas.current?.getContext("2d");
          if (!target) return;
          target.clearRect(0, 0, 20, 20);
          target.drawImage(image, 0, 0, 20, 20);
          setPainted(encoded);
        } finally {
          image.close();
        }
      } catch { /* Keep the default icon rather than resolving a URL. */ }
    }
    void draw(value);
    return () => { active = false; };
  }, [value]);
  const ready = value !== undefined && painted === value;
  return <span aria-hidden="true" className="relative inline-flex size-5 shrink-0 items-center justify-center">
    {!ready && <Package className="size-4 opacity-65" />}
    <canvas className="absolute inset-0 size-5" hidden={!ready} width={20} height={20} ref={canvas} />
  </span>;
}
