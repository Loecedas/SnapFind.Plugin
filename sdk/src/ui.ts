export interface UiActionButton {
  id: string;
  label: string;
  labelEn?: string;
  style?: "primary" | "secondary" | "danger";
  copyText?: string;
}

export interface ToastDirective {
  type: "toast";
  title: string;
  body: string;
  isError?: boolean;
}

export interface InlineCardDirective {
  type: "inline_card";
  title: string;
  body: string;
  copyable?: boolean;
  actions?: UiActionButton[];
}

export interface KeyValuePair {
  key: string;
  value: string;
}

export interface ResultPanelDirective {
  type: "result_panel";
  title: string;
  text?: string;
  markdown?: string;
  kvPairs?: KeyValuePair[];
  actions?: UiActionButton[];
}

export interface ListItemDirective {
  id: string;
  title: string;
  subtitle?: string;
  badge?: string;
  copyText?: string;
  actionId?: string;
}

export interface ListDirective {
  type: "list";
  title: string;
  items: ListItemDirective[];
  emptyText?: string;
}

export interface TableDirective {
  type: "table";
  title?: string;
  columns: string[];
  rows: string[][];
  allRows?: string[][];
  rawText?: string;
  autoCopiedFormat?: string;
  actions?: UiActionButton[];
}

export interface FormFieldDirective {
  key: string;
  label: string;
  type: "string" | "secret" | "bool" | "select" | "textarea";
  defaultValue?: string | boolean;
  options?: { value: string; label: string }[];
}

export interface FormDirective {
  type: "form";
  title: string;
  fields: FormFieldDirective[];
  submitActionId: string;
}

export type PluginUiDirective =
  | ToastDirective
  | InlineCardDirective
  | ResultPanelDirective
  | ListDirective
  | TableDirective
  | FormDirective;
