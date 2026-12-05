import type { DesktopBridge, HostArgs, HostOperation, HostResult } from "./bridge.ts";
import type { OptimizerToolProgress } from "./ai-protocol.ts";

type DiskOperation = Exclude<Extract<HostOperation, `disk.${string}` | `files.${string}` | "dialog.chooseFolder">, "disk.info">;
type Action = {
  label: string;
  path?: string;
  cancellable?: boolean;
  timeoutMs?: number;
  quiet?: boolean;
};
export type BusyState = Action & {
  phase: "waiting" | "cancelling" | "draining";
  progress: string | null;
  toolProgress?: OptimizerToolProgress;
  cancelNotice: string | null;
};
type Job = {
  id: string;
  status: BusyState;
  cancelRequested: boolean;
  deferredResult: (() => void) | null;
  cancelAccepted: () => void;
  dispose: () => void;
};

export class CancelledByHostError extends Error {
  constructor() {
    super("已取消，未生成新结果。");
    this.name = "CancelledByHostError";
  }
}

/** One owning request at a time; cancel acknowledgements are a separate request. */
export class RequestLane<Operation extends HostOperation = DiskOperation> {
  #bridge: DesktopBridge;
  #publish: (state: BusyState | null) => void;
  #active: Job | null = null;
  #closed = false;

  constructor(bridge: DesktopBridge, publish: (state: BusyState | null) => void) {
    this.#bridge = bridge;
    this.#publish = publish;
  }

  run<O extends Operation>(op: O, args: HostArgs<O>, action: Action): Promise<HostResult<O>> | null {
    if (this.#closed || this.#active) return null;
    const initial: BusyState = { ...action, phase: "waiting", progress: null, cancelNotice: null };
    let earlyProgress: string | null = null;
    let earlyTool: OptimizerToolProgress | undefined;
    let job: Job | undefined;
    const ticket = this.#bridge.request(op, args, {
      timeoutMs: action.timeoutMs,
      onProgress: (message) => {
        if (!job) earlyProgress = message;
        else if (this.#active === job) {
          job.status = { ...job.status, progress: message };
          if (!job.cancelRequested) this.#publish(job.status);
        }
      },
      onToolProgress: (value) => {
        if (!job) earlyTool = value;
        else if (this.#active === job && !job.cancelRequested) {
          job.status = { ...job.status, toolProgress: value };
          this.#publish(job.status);
        }
      },
    });
    initial.progress = earlyProgress;
    if (earlyTool) initial.toolProgress = earlyTool;
    return new Promise((resolve, reject) => {
      const finish = (settle: () => void) => {
        if (this.#active !== job) return;
        this.#active = null;
        this.#publish(null);
        settle();
      };
      const onResult = (settle: () => void) => {
        if (!job || this.#active !== job) return;
        if (job.status.phase === "draining") job.cancelAccepted();
        else if (job.cancelRequested) job.deferredResult = () => finish(settle);
        else finish(settle);
      };
      const abandon = () => {
        ticket.abandon();
        reject(new CancelledByHostError());
      };
      job = {
        id: ticket.id,
        status: initial,
        cancelRequested: false,
        deferredResult: null,
        cancelAccepted: () => finish(abandon),
        dispose: abandon,
      };
      this.#active = job;
      this.#publish(initial);
      void ticket.result.then(
        (value) => onResult(() => resolve(value)),
        (error: unknown) => onResult(() => reject(error)),
      );
    });
  }

  async cancel(): Promise<void> {
    const job = this.#active;
    if (!job?.status.cancellable || job.cancelRequested) return;
    job.cancelRequested = true;
    job.status = { ...job.status, phase: "cancelling", cancelNotice: null };
    this.#publish(job.status);
    let accepted = false;
    try {
      const result = await this.#bridge.request("host.cancel", { requestId: job.id }, { timeoutMs: 8_000 }).result;
      accepted = result.cancelled;
    } catch {
      // An unconfirmed cancel does not justify dropping the active request.
    }
    if (this.#active !== job) return;
    if (accepted) {
      // The C# worker may still be unwinding after the cancellation ack.
      if (job.deferredResult) job.cancelAccepted();
      else {
        job.status = { ...job.status, phase: "draining" };
        this.#publish(job.status);
      }
    }
    else {
      job.cancelRequested = false;
      if (job.deferredResult) job.deferredResult();
      else {
        job.status = { ...job.status, phase: "waiting", cancelNotice: "未确认取消，仍在等待结果。" };
        this.#publish(job.status);
      }
    }
  }

  dispose(): void {
    this.#closed = true;
    const job = this.#active;
    this.#active = null;
    job?.dispose();
  }
}
