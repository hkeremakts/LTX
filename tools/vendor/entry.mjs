// Everything the app may import from "/lib/codemirror.js".
export {
  Annotation, ChangeSet, Compartment, EditorSelection, EditorState, RangeSet,
  StateEffect, StateField, Text, Transaction,
} from "@codemirror/state";
export {
  Decoration, EditorView, ViewPlugin, WidgetType, drawSelection,
  highlightActiveLine, highlightActiveLineGutter, highlightSpecialChars, keymap, lineNumbers,
} from "@codemirror/view";
export { defaultKeymap, history, historyKeymap, indentWithTab } from "@codemirror/commands";
export { HighlightStyle, StreamLanguage, bracketMatching, syntaxHighlighting } from "@codemirror/language";
export { highlightSelectionMatches, search, searchKeymap } from "@codemirror/search";
export { collab, getSyncedVersion, receiveUpdates, sendableUpdates } from "@codemirror/collab";
export { unifiedMergeView } from "@codemirror/merge";
export { stex } from "@codemirror/legacy-modes/mode/stex";
export { tags } from "@lezer/highlight";
