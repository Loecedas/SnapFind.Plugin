export interface HttpFetchRequest {
  url: string;
  method?: "GET" | "POST" | "PUT" | "PATCH" | "DELETE" | "HEAD";
  headers?: Record<string, string>;
  body?: string;
  timeoutMs?: number;
}

export interface HttpFetchResponse {
  ok: boolean;
  status: number;
  headers: Record<string, string>;
  body: string;
  error?: string;
}

export interface CaptureResult {
  canceled: boolean;
  text: string;
  pngBase64?: string;
}

export interface OcrBlock {
  text: string;
  x: number;
  y: number;
  width: number;
  height: number;
  confidence?: number;
}

export interface OcrBlockResult {
  blocksAvailable: boolean;
  text: string;
  blocks: OcrBlock[];
}

export interface TableCaptureResult {
  canceled: boolean;
  pngBase64?: string;
  text: string;
  blocksAvailable: boolean;
  blocks: OcrBlock[];
}

export interface HostApi {
  getSettings(): Promise<Record<string, unknown>>;
  saveSetting(key: string, value: unknown): Promise<boolean>;
  getClipboardText(): Promise<string | null>;
  setClipboardText(text: string): Promise<boolean>;
  setClipboardTable(tsv: string, html?: string | null): Promise<boolean>;
  capture(): Promise<CaptureResult>;
  captureTable(): Promise<TableCaptureResult>;
  recognize(pngBase64: string): Promise<string>;
  recognizeBlocks(pngBase64: string): Promise<OcrBlockResult>;
  decodeBarcode?(request: string | Record<string, unknown>): Promise<{ handled: boolean; text: string; available?: boolean; barcodes?: string[] }>;
  pasteToActiveApp?(text?: string): Promise<boolean>;
  getStagedTexts(): Promise<string[]>;
  showResult(text: string): Promise<void>;
  showNotification(title: string, message: string): Promise<void>;
  openSearch(query: string): Promise<boolean>;
  openExternal(url: string): Promise<boolean>;
  httpFetch(request: HttpFetchRequest): Promise<HttpFetchResponse>;
  storageGet(key: string): Promise<string | null>;
  storageSet(key: string, value: string): Promise<boolean>;
  storageDelete(key: string): Promise<boolean>;
  log(message: string, level?: "debug" | "info" | "warn" | "error"): void;
}
