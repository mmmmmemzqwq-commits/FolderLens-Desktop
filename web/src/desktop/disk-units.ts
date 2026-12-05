import { createContext, useContext } from "react";
import { DEFAULT_SIZE_UNIT, formatDiskBytes, type SizeUnit } from "./disk-values";

export const DiskUnitContext = createContext<SizeUnit>(DEFAULT_SIZE_UNIT);

export function useDiskUnits() {
  const unit = useContext(DiskUnitContext);
  const formatSize: typeof formatDiskBytes = (bytes, options) => formatDiskBytes(bytes, { ...options, unit });
  return { unit, formatSize };
}
