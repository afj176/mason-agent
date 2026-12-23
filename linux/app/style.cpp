#include "style.hpp"

#include <cmath>
#include <map>
#include <memory>

#include "util.hpp"

namespace mason::app {

namespace {

const char* const kResources = "/site/masonagent/MasonAgent/";

// Status colours are shared by every family, so a failure reads the same in each theme (as on Windows).
struct Status { uint32_t success, caution, critical; };
constexpr Status kLightStatus{0x14734A, 0x8A5A00, 0xAF2323};
constexpr Status kDarkStatus{0x7EE0A6, 0xF2C66D, 0xFF9D94};

std::string rgba(uint32_t rgb, double alpha) {
    return "rgba(" + std::to_string((rgb >> 16) & 0xFF) + ", " + std::to_string((rgb >> 8) & 0xFF) + ", " + std::to_string(rgb & 0xFF) + ", " + std::to_string(alpha) + ")";
}

// In high contrast libadwaita's own colours win; only Mason's extra names are defined, from the theme's own.
const char* const kHighContrast = R"css(
@define-color mason_muted @window_fg_color;
@define-color mason_seam @borders;
@define-color mason_pane @window_bg_color;
@define-color mason_fit_good @success_color;
@define-color mason_fit_tight @warning_color;
@define-color mason_fit_over @error_color;
@define-color mason_accent_hover @accent_bg_color;
@define-color mason_accent_pressed @accent_bg_color;
)css";

const char* const kWidgets = R"css(
.brand-title { font-weight: 800; font-size: 1.08em; letter-spacing: -0.01em; }
.speaker-name { font-weight: 700; }
.speaker-you { font-weight: 600; color: @mason_muted; }
.you-avatar { border-radius: 999px; background: alpha(@view_fg_color, 0.09); min-width: 28px; min-height: 28px; }
.turn { margin-bottom: 6px; }
.tool-card { background: alpha(@card_bg_color, 0.7); border: 1px solid @mason_seam; border-radius: 12px; padding: 4px 10px; }
.tool-card expander title { padding: 2px 0; }
.summary-line { font-size: 0.9em; color: @mason_muted; }
.changed-link { padding: 2px 8px; border-radius: 8px; font-weight: 600; }
.request-bubble { background: alpha(@accent_bg_color, 0.16); border-radius: 14px; padding: 10px 14px; }
.code-block { background: alpha(@view_fg_color, 0.07); border: 1px solid alpha(@view_fg_color, 0.06); border-radius: 10px; padding: 10px 12px; }
.approval-card { background: @card_bg_color; border: 1px solid alpha(@accent_bg_color, 0.55); border-radius: 16px; padding: 16px; }
.command-box { background: alpha(@view_fg_color, 0.07); border-radius: 6px; padding: 8px 10px; }
.composer-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 18px; padding: 10px 12px 10px 12px; box-shadow: 0 10px 28px alpha(black, 0.12); }
.composer-card:focus-within { border-color: alpha(@accent_bg_color, 0.75); }
.composer-card textview, .composer-card textview text { background: transparent; }
.composer-card scrolledwindow { background: transparent; }
.chip, .composer-card dropdown > button { border-radius: 10px; background: alpha(@view_fg_color, 0.07); padding: 4px 10px; min-height: 30px; box-shadow: none; }
.composer-hint { font-size: 0.85em; color: @mason_muted; }
.send-round { border-radius: 999px; min-width: 40px; min-height: 40px; padding: 0; }
.suggested-action:hover { background-color: @mason_accent_hover; }
.suggested-action:active, .suggested-action:checked { background-color: @mason_accent_pressed; }
.status-bar { border-top: 1px solid @mason_seam; padding: 5px 16px; font-size: 0.85em; color: @mason_muted; }
.state-row { padding: 2px 4px; }
.state-row label { color: @mason_muted; }
.welcome-title { font-size: 2.1em; font-weight: 800; letter-spacing: -0.02em; }
.welcome-lede { font-size: 1.1em; color: @mason_muted; }
.problem-notice { padding: 14px 18px; }
.notice-title { font-size: 1.25em; font-weight: 700; }
.diff-added { color: @success_color; background: alpha(@success_color, 0.12); }
.diff-removed { color: @error_color; background: alpha(@error_color, 0.12); }
.chip-menu > button { border-radius: 10px; background: alpha(@view_fg_color, 0.07); padding: 4px 10px; min-height: 30px; box-shadow: none; font-weight: 700; }
.comment-pin { opacity: 0.45; }
.comment-pin > button { min-height: 0; min-width: 0; padding: 0 3px; -gtk-icon-size: 11px; }
.comment-pin:hover, .comment-pin:focus-within { opacity: 1; }
.comment-chip { background: alpha(@accent_bg_color, 0.12); border-radius: 8px; padding: 2px 4px 2px 10px; }
.milestone { padding: 12px; }
.state-pill { border-radius: 999px; padding: 1px 9px; font-size: 0.82em; font-weight: 700; }
.state-done { color: @success_color; background: alpha(@success_color, 0.14); }
.state-ready { color: @accent_color; background: alpha(@accent_bg_color, 0.16); }
.state-recheck { color: @warning_color; background: alpha(@warning_color, 0.16); }
.state-blocked { color: @mason_muted; background: alpha(@view_fg_color, 0.08); }
.project-row { font-weight: 700; }
.session-state { font-size: 0.82em; color: @mason_muted; }
.navigation-sidebar row { border-radius: 10px; }
.navigation-sidebar row:selected { background: alpha(@accent_bg_color, 0.20); }
.sidebar-pane { background: @sidebar_bg_color; }
.sidebar-pane list { background: transparent; }
.section-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 16px; padding: 16px; }
.models-hero { padding: 4px 4px 8px 4px; }
.models-hero-title { font-size: 1.3em; font-weight: 700; }
/* The theme picker: one card per family, its light and dark previews under the name. */
.theme-choice { border-radius: 14px; padding: 10px; background: transparent; border: 2px solid @mason_seam; box-shadow: none; }
.theme-choice:hover { background: alpha(@view_fg_color, 0.04); }
.theme-choice:checked { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.10); color: @window_fg_color; }
.theme-choice-name { font-weight: 700; }
/* A model's panel: fit tones are always paired with their words, never colour alone. */
.fit-good { color: @mason_fit_good; }
.fit-tight { color: @mason_fit_tight; }
.fit-over { color: @mason_fit_over; }
.fit-muted { color: @mason_muted; }
.fit-dot { min-width: 8px; min-height: 8px; border-radius: 999px; background: @mason_muted; }
.fit-dot.fit-good { background: @mason_fit_good; }
.fit-dot.fit-tight { background: @mason_fit_tight; }
.fit-dot.fit-over { background: @mason_fit_over; }
.fit-bar trough { min-height: 6px; border-radius: 3px; background: alpha(@view_fg_color, 0.08); }
.fit-bar progress { min-height: 6px; border-radius: 3px; background: @mason_muted; }
.fit-bar.fit-good progress { background: @mason_fit_good; }
.fit-bar.fit-tight progress { background: @mason_fit_tight; }
.fit-bar.fit-over progress { background: @mason_fit_over; }
.fit-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 12px 14px; }
.fit-title { font-weight: 600; }
.fit-detail { font-size: 12px; color: @mason_muted; }
.fit-status { font-size: 13px; color: @mason_muted; }
.model-title { font-size: 22px; font-weight: 600; letter-spacing: -0.01em; }
.model-chip { font-size: 12px; font-weight: 600; padding: 2px 9px; border-radius: 999px; border: 1px solid @mason_seam; color: @mason_muted; }
.detail-heading { font-weight: 600; }
.help-button > button { min-width: 20px; min-height: 20px; padding: 0; border-radius: 999px; font-size: 11px; border: 1px solid @mason_seam; color: @mason_muted; background: transparent; box-shadow: none; }
.ladder-track { background: alpha(@view_fg_color, 0.04); border: 1px solid @mason_seam; border-radius: 12px; padding: 4px; }
.ladder-step { border-radius: 9px; padding: 8px 0 7px 0; background: transparent; box-shadow: none; }
.ladder-step:hover { background: alpha(@view_fg_color, 0.06); }
.ladder-step:checked { background: alpha(@view_fg_color, 0.13); color: @window_fg_color; }
.ladder-step .step-label { font-weight: 700; font-size: 15px; }
.ladder-step .step-memory { font-size: 11px; font-feature-settings: "tnum"; }
.suggest-button { font-size: 12px; font-weight: 600; padding: 3px 10px; min-height: 0; color: @accent_color; background: transparent; border: 1px solid @mason_seam; }
.start-button { min-height: 44px; font-weight: 700; }
.model-action { min-height: 40px; padding: 0 10px; border-radius: 8px; }
.model-action label { font-weight: normal; }
.model-actions { margin: -6px -10px 0 -10px; }
.model-footer { border-top: 1px solid @mason_seam; padding-top: 14px; font-size: 12px; color: @mason_muted; }
.footer-button > button { font-size: 12px; font-weight: normal; padding: 3px 10px; min-height: 0; background: transparent; border: 1px solid @mason_seam; }
/* Notes: the tab on the request box's top edge, the tray behind it, and Mason's suggestion under an answer. */
.notes-tab { background: @mason_pane; color: @window_fg_color; border: 1px solid @mason_seam; border-bottom-width: 0; border-radius: 10px 10px 0 0; padding: 3px 10px 3px 12px; min-height: 0; box-shadow: none; font-size: 0.88em; font-weight: 600; }
.notes-tab:hover { background: mix(@mason_pane, @window_fg_color, 0.06); }
.notes-tab.open { color: @accent_color; }
.notes-badge { background: @accent_bg_color; color: @accent_fg_color; border-radius: 999px; padding: 0 6px; font-size: 0.82em; font-weight: 700; }
.notes-badge.empty { background: alpha(@window_fg_color, 0.10); color: @mason_muted; }
.notes-tray { background: @mason_pane; border: 1px solid @mason_seam; border-bottom-width: 0; border-radius: 16px 16px 0 0; padding: 14px 16px 12px 16px; box-shadow: 0 -10px 26px alpha(black, 0.10); }
.notes-title { font-weight: 700; }
.notes-muted { color: @mason_muted; font-size: 0.9em; }
.notes-small { font-size: 0.88em; padding: 2px 10px; min-height: 28px; }
.notes-icon { min-width: 24px; min-height: 24px; padding: 0; }
.notes-link { color: @accent_color; font-size: 0.9em; padding: 2px 6px; min-height: 0; }
.notes-about-chip { background: alpha(@accent_bg_color, 0.14); border-radius: 8px; padding: 0 0 0 8px; font-size: 0.88em; }
.notes-starter { font-size: 0.88em; }
.notes-confirm { background: alpha(@error_color, 0.08); border: 1px solid alpha(@error_color, 0.35); border-radius: 10px; padding: 6px 6px 6px 12px; }
.note-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 10px; padding: 6px 4px 6px 4px; }
.note-text-button { padding: 2px 6px; min-height: 0; font-weight: normal; }
.note-text-button:hover { background: alpha(@accent_bg_color, 0.08); }
.note-meta { font-size: 0.82em; color: @mason_muted; margin: 0 6px; }
.note-card.stale .note-text, .note-card.stale .note-meta { opacity: 0.6; }
.note-card .notes-small { margin: 2px 0 2px 6px; }
.suggestion-card { background: @card_bg_color; border: 1px solid alpha(@accent_bg_color, 0.55); border-radius: 14px; padding: 12px 14px; }
.state-danger { color: @error_color; background: alpha(@error_color, 0.14); }
.state-row label.state-pill.state-done { color: @success_color; }
.state-row label.state-pill.state-recheck { color: @warning_color; }
.state-row label.state-pill.state-ready { color: @accent_color; }
.state-row label.state-pill.state-blocked { color: @mason_muted; }
.state-row label.state-pill.state-danger { color: @error_color; }
.session-state.warning { color: @warning_color; }
.session-state.error { color: @error_color; }
.ending-card { background: @card_bg_color; border: 1px solid @mason_seam; border-left-width: 4px; border-radius: 14px; padding: 12px 14px; }
.ending-card.tone-warning { border-left-color: @warning_color; background: alpha(@warning_color, 0.06); }
.ending-card.tone-warning .ending-glyph { color: @warning_color; }
.ending-card.tone-danger { border-left-color: @error_color; background: alpha(@error_color, 0.06); }
.ending-card.tone-danger .ending-glyph { color: @error_color; }
.ending-card .ending-title { font-weight: 700; }
.ending-card .changed-link { padding: 0 4px; min-height: 0; }
/* The side panel's header. */
.surface-header { padding: 0 12px 0 14px; border-bottom: 1px solid @mason_seam; }
.surface-title { font-weight: 800; font-size: 1.08em; }
/* The session bar's chips: the published pull request, and background tasks while any is going. */
.session-chip { padding: 2px 10px; min-height: 0; border-radius: 999px; font-size: 0.88em; font-weight: 700; box-shadow: none;
  background: alpha(@view_fg_color, 0.07); }
.session-chip.session-chip-live { color: @accent_color; background: alpha(@accent_bg_color, 0.16); }
/* The request box's Access and Tools chips and their popovers. */
.count-pill { font-size: 0.8em; font-weight: 800; padding: 0 7px; border-radius: 999px; min-width: 12px;
  color: @accent_fg_color; background: @accent_bg_color; }
.always-pill { font-size: 0.8em; font-weight: 700; padding: 2px 8px; border-radius: 999px; color: @mason_muted; background: alpha(@view_fg_color, 0.08); }
.tool-row { padding: 5px 2px; }
.access-section { font-size: 0.9em; }
/* Room at the update notice's end for its close button. */
banner.update-banner > revealer > widget { padding-right: 44px; }
/* The request box's control row (docs/design/run-screen.md §3): every control 32 px high (30 px inside a 1 px border),
   with the same border, radius, font size and weight; icons 14 px. Send is the accent-filled one. */
button.composer-control, .composer-control > button { min-height: 30px; padding: 0 12px; font-size: 13px; font-weight: 600; border-radius: 8px;
  border: 1px solid @mason_seam; background: alpha(@view_fg_color, 0.05); box-shadow: none; }
button.composer-control:hover, .composer-control > button:hover { background: alpha(@view_fg_color, 0.09); }
button.composer-control image, .composer-control > button image { -gtk-icon-size: 14px; }
button.composer-control.suggested-action { background: @accent_bg_color; color: @accent_fg_color; border-color: transparent; }
button.composer-control.suggested-action:hover { background: @mason_accent_hover; }
button.composer-control.suggested-action:disabled { opacity: 0.5; }
.mode-switch > button.composer-control { padding: 0 14px; }
.mode-switch > button.composer-control:first-child { border-radius: 8px 0 0 8px; }
.mode-switch > button.composer-control:last-child { border-radius: 0 8px 8px 0; border-left-width: 0; }
.mode-switch > button.composer-control:checked { background: alpha(@accent_bg_color, 0.18); color: @accent_color; }
.composer-footer .composer-hint { font-size: 12px; }
.context-bar trough { min-height: 4px; min-width: 70px; border-radius: 2px; background: alpha(@view_fg_color, 0.10); }
.context-bar progress { min-height: 4px; border-radius: 2px; background: @accent_bg_color; }
.live-strip { font-size: 13px; color: @mason_muted; }
.state-row > label { font-size: 13px; }
/* ---- The thread-first window (docs/design/thread-first.md): 13 px UI, 14 px chat at 1.6, 28 px controls with a 6 px
   radius, 30 px rows, cards on the card colour with a 1 px hairline and a 12 px radius. The accent is kept for the
   primary button, Send, links and the review dot. ---- */
window.background { font-size: 13px; }
headerbar.title-bar { min-height: 40px; box-shadow: none; border-bottom: 1px solid @mason_seam; }
headerbar.title-bar .brand-title { font-weight: 600; font-size: 13px; }
button.header-icon { min-width: 28px; min-height: 28px; padding: 0; border-radius: 6px; }
menubutton.model-chip-button > button { min-height: 24px; border: 1px solid @mason_seam; padding: 0 10px; border-radius: 6px; font-size: 12px; font-weight: normal; box-shadow: none;
  background: alpha(@view_fg_color, 0.05); color: @mason_muted; }
.model-dot, .nav-dot { min-width: 6px; min-height: 6px; border-radius: 3px; background: @mason_muted; }
.model-dot.dot-ready { background: @success_color; }
.model-dot.dot-loading { background: transparent; border: 1.5px solid @accent_bg_color; min-width: 3px; min-height: 3px; }
menubutton.model-chip-button.chip-failed > button { background: alpha(@error_color, 0.12); color: @error_color; }
menubutton.why-button > button { min-height: 26px; padding: 0 6px; font-size: 12px; font-weight: normal; color: @error_color; }
.held-row { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; padding: 10px 12px; }
.held-note { font-size: 13px; color: @mason_muted; }
.composer-card.composer-compact { border-radius: 12px; padding: 4px 6px 4px 0; }
.composer-card.composer-compact .composer-row { padding: 0 4px; }
.model-dot.dot-failed { background: @error_color; }
.nav-dot { background: @accent_bg_color; }
.sidebar-pane { padding: 10px 8px; }
.sidebar-pane list.navigation-sidebar { padding: 0; margin: 0; }
.sidebar-pane list.navigation-sidebar > row { min-height: 30px; padding: 0 10px; margin: 1px 0; border-radius: 6px; }
.sidebar-pane list.navigation-sidebar > row:hover { background: alpha(@view_fg_color, 0.05); }
.sidebar-pane list.navigation-sidebar > row:selected, .sidebar-pane list.navigation-sidebar > row.nav-current { background: alpha(@view_fg_color, 0.09); color: @window_fg_color; font-weight: 500; }
.sidebar-pane .session-list > row:not(:selected) .item-row label { color: @mason_muted; }
.sidebar-pane row.new-session-row { min-height: 32px; border: 1px solid @mason_seam; border-radius: 8px; background: @card_bg_color; font-weight: 500; margin-bottom: 4px; }
.nav-accel { font-size: 11px; color: @mason_muted; }
.sidebar-pane row.group-row { min-height: 0; padding: 14px 10px 4px 10px; background: none; }
.caps-label { font-size: 11px; font-weight: 600; color: @mason_muted; letter-spacing: 0.04em; }
button.group-add { min-width: 20px; min-height: 20px; padding: 0; opacity: 0; -gtk-icon-size: 12px; }
row.group-row:hover button.group-add, button.group-add:focus { opacity: 1; }
.review-dot { min-width: 6px; min-height: 6px; border-radius: 3px; background: @accent_bg_color; }
.running-dot { min-width: 6px; min-height: 6px; border-radius: 3px; background: alpha(@accent_bg_color, 0.55); }
.sidebar-pane.rail { padding: 10px 6px; }
.session-header { min-height: 48px; padding: 0 20px; border-bottom: 1px solid @mason_seam; }
.session-title { font-weight: 600; font-size: 14px; }
.session-where { font-size: 12px; color: @mason_muted; }
button.header-button { min-height: 28px; padding: 0 10px; border-radius: 6px; font-weight: normal; box-shadow: none;
  border: 1px solid @mason_seam; background: @card_bg_color; }
button.header-button:hover { background: mix(@card_bg_color, @view_fg_color, 0.04); }
button.header-button.suggested-action { background: @accent_bg_color; color: @accent_fg_color; border-color: transparent; font-weight: 500; }
button.header-button.flat { border-color: transparent; background: transparent; }
.figure-added { color: @success_color; font-family: monospace; font-size: 11px; }
.figure-removed { color: @error_color; font-family: monospace; font-size: 11px; }
/* The Files panel's tree, and the @ picker over the request box. */
.file-mark { color: @warning_color; font-family: monospace; font-size: 11px; font-weight: bold; }
.file-tree row { min-height: 26px; padding: 0 6px; }
.file-tree .file-folder { color: @mason_muted; }
.file-tree .file-name { font-size: 13px; }
.file-tree .file-where { font-size: 11px; color: @mason_muted; }
.mention-picker row { min-height: 26px; padding: 2px 8px; }
.mention-picker .file-where { font-size: 11px; color: @mason_muted; }
.reference-chip { min-height: 22px; padding: 0 8px; border-radius: 11px; font-size: 12px; }
/* The thread. */
.turn { margin-bottom: 0; }
label.request-bubble { background: alpha(@view_fg_color, 0.055); border-radius: 12px; padding: 10px 14px; font-size: 14px; }
.answer label { font-size: 14px; line-height: 1.6; }
.live-row { min-height: 24px; font-size: 13px; }
.live-row label { font-size: 13px; }
.thinking-row .live-row label { color: @mason_muted; }
.activity-line { min-height: 24px; font-size: 12px; }
.tabular { font-feature-settings: "tnum"; }
button.jump-pill { padding: 4px 14px; min-height: 0; font-size: 12px; box-shadow: 0 2px 8px alpha(black, 0.18); }
button.worked-line { min-height: 28px; padding: 0 10px; border-radius: 6px; font-size: 12px; font-weight: normal; box-shadow: none;
  border: 1px solid @mason_seam; background: @card_bg_color; color: @mason_muted; }
.worked-rows { padding: 6px 0 0 12px; }
button.link-button-small { font-size: 12px; color: @accent_color; padding: 0 4px; min-height: 0; font-weight: normal; }
.result-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 12px; }
.result-header { padding: 12px 14px; border-bottom: 1px solid alpha(@view_fg_color, 0.05); }
.result-headline { font-weight: 600; font-size: 14px; }
.result-count { color: @mason_muted; }
.result-titles > flowboxchild { padding: 0; min-height: 0; background: none; }
.result-files { font-family: monospace; font-size: 12px; color: @mason_muted; }
.result-files .figure-added, .result-files .figure-removed { font-size: 12px; }
.result-file-list { padding: 4px 14px; }
.result-file { min-height: 28px; }
.result-file-path { font-family: monospace; font-size: 12.5px; }
.result-file-size .figure-added, .result-file-size .figure-removed { font-size: 12px; }
.result-file-more { font-size: 12px; color: @mason_muted; margin: 2px 0 4px 0; }
button.result-link { font-size: 12px; color: @accent_color; padding: 0 4px; min-height: 0; font-weight: normal; background: none; }
.result-footer { padding: 10px 14px; border-top: 1px solid alpha(@view_fg_color, 0.05); background: @window_bg_color; border-radius: 0 0 12px 12px; }
button.result-action { min-height: 30px; padding: 0 12px; border-radius: 6px; font-weight: normal; box-shadow: none; border: 1px solid @mason_seam; background: @card_bg_color; }
button.result-action.suggested-action { background: @accent_bg_color; color: @accent_fg_color; border-color: transparent; font-weight: 500; }
button.result-action.flat { border-color: transparent; background: transparent; color: @mason_muted; padding: 0 4px; }
button.result-file-more { font-size: 12px; color: @accent_color; padding: 0 4px; min-height: 0; font-weight: normal; background: none; margin: 2px 0 4px 0; }
/* The answers panel on top of the message box (docs/design/asks.md §1 and §2). */
.asks-panel { background: @card_bg_color; border: 1px solid alpha(@accent_bg_color, 0.45); border-radius: 14px; padding: 6px 0; }
.asks-header { padding: 6px 12px 6px 14px; min-height: 30px; }
.asks-title { font-size: 14px; font-weight: 600; }
.asks-now { font-size: 12px; color: @mason_muted; }
button.asks-close { min-width: 24px; min-height: 24px; padding: 0; }
button.asks-row { min-height: 40px; padding: 0 14px; border-radius: 0; font-weight: normal; box-shadow: none; background: none; }
button.asks-row.highlighted { background: alpha(@accent_bg_color, 0.08); }
.asks-number { font-family: monospace; font-size: 11px; color: @mason_muted; min-width: 14px; }
button.asks-row.highlighted .asks-number { color: @accent_color; }
.asks-answer { font-size: 14px; font-weight: 500; }
.asks-recommended { font-size: 12px; color: @mason_muted; }
.asks-arrow { color: @accent_color; }
.asks-own { border-top: 1px solid @mason_seam; padding: 6px 12px 2px 14px; }
.asks-own entry { background: none; border: none; box-shadow: none; outline: none; min-height: 32px; padding-left: 0; }
.asks-hint { font-size: 12px; color: @mason_muted; }
/* The sidebar's pill for a session waiting on an ask. */
.asks-pill { font-size: 10px; font-weight: 600; padding: 1px 6px; border-radius: 8px; background: alpha(@accent_bg_color, 0.16); color: @accent_color; }
/* The request box. */
.composer-card { border-radius: 14px; padding: 0; border-color: @mason_seam; box-shadow: 0 1px 2px alpha(black, 0.04); }
.composer-card:focus-within { border-color: alpha(@view_fg_color, 0.25); }
.composer-card textview { font-size: 14px; }
.composer-row { padding: 6px 8px 8px 8px; }
.composer-hint { font-size: 14px; color: @mason_muted; }
menubutton.composer-icon > button, button.composer-icon { min-width: 28px; min-height: 28px; padding: 0; border-radius: 6px; background: transparent; box-shadow: none; }
.segmented { min-height: 28px; border-radius: 6px; background: alpha(@view_fg_color, 0.05); padding: 2px; }
.segmented > button.segment { min-height: 24px; padding: 0 10px; border-radius: 5px; font-size: 12px; font-weight: normal; background: transparent; box-shadow: none; color: @mason_muted; }
.segmented > button.segment:checked { background: @card_bg_color; color: @window_fg_color; font-weight: 500; box-shadow: 0 1px 1px alpha(black, 0.06); }
/* The row that adds a saved rule: its choices are as high as the text box and the button beside them. */
.rule-line .segmented { min-height: 30px; }
.rule-line .segmented > button.segment { min-height: 30px; font-size: 13px; }
menubutton.composer-chip > button, button.composer-chip { min-height: 28px; padding: 0 8px; border-radius: 6px; font-size: 12px; font-weight: normal; background: transparent; box-shadow: none; color: @mason_muted; }
menubutton.thinking-chip > button { min-height: 26px; border: 1px solid @mason_seam; }
menubutton.composer-chip > button:hover, button.composer-chip:hover { background: alpha(@view_fg_color, 0.05); }
.context-count { font-size: 11px; color: @mason_muted; }
button.send-square { min-width: 28px; min-height: 28px; padding: 0; border-radius: 7px; }
button.send-square:not(.suggested-action) { background: alpha(@view_fg_color, 0.08); }
.plus-menu button.plus-row, .plus-menu menubutton.plus-row > button { min-height: 30px; padding: 0 10px; border-radius: 6px; font-weight: normal; background: transparent; box-shadow: none; }
.plus-menu button.plus-row:hover, .plus-menu menubutton.plus-row > button:hover { background: alpha(@view_fg_color, 0.06); }
menubutton.comments-pill > button { min-height: 24px; padding: 0 10px; border-radius: 999px; font-size: 12px; font-weight: 500; box-shadow: none; background: alpha(@view_fg_color, 0.06); }
/* The access chip and its menu (docs/design/access.md): accent-tinted, 28 px like the other controls. */
menubutton.access-chip > button { min-height: 26px; padding: 0 8px; border-radius: 6px; font-size: 12px; font-weight: 500; box-shadow: none;
  background: alpha(@accent_bg_color, 0.12); color: @accent_color; border: 1px solid alpha(@accent_bg_color, 0.7); }
menubutton.access-chip > button:hover { background: alpha(@accent_bg_color, 0.2); }
/* Full access (board A): amber border, light amber fill, shield icon. The "Commands allowed ✕" pill after the chip (board B). */
menubutton.access-chip.access-full > button { background: alpha(@warning_bg_color, 0.14); color: @warning_color; border: 1px solid alpha(@warning_bg_color, 0.8); }
menubutton.access-chip.access-full > button:hover { background: alpha(@warning_bg_color, 0.22); }
.commands-pill { min-height: 24px; padding: 0 2px 0 10px; border-radius: 999px; font-size: 12px; font-weight: 500; background: alpha(@warning_bg_color, 0.14); color: @warning_color; border: 1px solid alpha(@warning_bg_color, 0.6); }
.commands-pill button.commands-pill-close { min-height: 20px; min-width: 20px; padding: 0; border-radius: 999px; }
.full-access-dialog button.suggested { background: @warning_bg_color; color: @warning_fg_color; }
.access-hint { font-size: 11px; color: @mason_muted; }
/* Computer use (docs/design/computer-use.md §7): the ask's reason, limit and amber warning (board A); the strip and the
   step lines (board C). */
.app-access-card .app-access-reason { color: @window_fg_color; }
.app-access-card .app-access-limit { color: @mason_muted; }
.app-access-card .app-access-warning { color: @warning_color; font-weight: 500; }
window.computer-strip { background: alpha(@window_bg_color, 0.96); border: 1px solid alpha(@accent_bg_color, 0.6); border-radius: 999px; }
.computer-strip-dot { color: @accent_color; font-size: 10px; }
.computer-strip-text { font-weight: 600; font-size: 13px; }
.computer-strip-hint { color: @mason_muted; font-size: 12px; }
.computer-step { font-size: 12px; }
.app-letter { background: @accent_bg_color; color: @accent_fg_color; border-radius: 7px; font-weight: 700; font-size: 15px; }
.computer-step-refused { font-size: 12px; color: @error_color; }
.access-menu button.level-row { padding: 6px 8px; border-radius: 6px; font-weight: normal; }
.access-menu button.level-row.level-current { background: alpha(@accent_bg_color, 0.08); }
.access-menu .level-check { color: @accent_color; }
.level-name { font-size: 13px; font-weight: 600; }
.level-detail { font-size: 12px; color: @mason_muted; }
.access-line { padding: 4px 8px; min-height: 32px; font-size: 13px; }
.access-line .segmented { min-height: 24px; }
.access-line .segmented > button.segment { min-height: 20px; padding: 0 8px; }
button.access-more { font-size: 12px; color: @mason_muted; padding: 2px 8px; min-height: 0; font-weight: normal; background: none; box-shadow: none; }
button.access-more:hover { color: @accent_color; }
/* The new-session screen and the first launch. */
.new-title { font-size: 26px; font-weight: 600; }
button.suggestion-chip { min-height: 30px; padding: 0 12px; border-radius: 15px; font-weight: normal; box-shadow: none; border: 1px solid @mason_seam; background: @card_bg_color; color: alpha(@window_fg_color, 0.85); }
.composer-hero { margin-top: 8px; }
/* The side panel: tabs, then the review panel. */
.side-panel { border-left: 1px solid @mason_seam; }
.surface-header { min-height: 48px; padding: 0 10px 0 14px; }
button.panel-tab { min-height: 30px; padding: 0 10px; border-radius: 6px; font-weight: normal; background: transparent; box-shadow: none; color: @mason_muted; }
button.panel-tab.panel-tab-selected { background: alpha(@view_fg_color, 0.07); color: @window_fg_color; font-weight: 500; }
.live-pill { font-size: 11px; font-weight: 600; color: @accent_color; }
.review-files { border-right: 1px solid @mason_seam; background: @mason_pane; }
button.review-file-row { min-height: 30px; padding: 0 8px; border-radius: 6px; font-weight: normal; }
button.review-file-row.review-file-chosen { background: alpha(@view_fg_color, 0.07); }
.file-dot { min-width: 6px; min-height: 6px; border-radius: 3px; background: alpha(@view_fg_color, 0.25); }
.file-dot.file-dot-chosen { background: @accent_bg_color; }
.review-kept-mark { color: @success_color; font-size: 11px; }
.review-undone-mark { color: @mason_muted; font-size: 11px; }
.review-state { font-size: 11px; color: @mason_muted; }
.file-figures .figure-added { font-size: 11px; }
.review-tally { font-size: 12px; color: @mason_muted; padding: 10px 12px; border-top: 1px solid @mason_seam; }
.surface-header button.header-button { min-height: 30px; }
.review-file-header { min-height: 40px; padding: 0 14px; border-bottom: 1px solid @mason_seam; }
.review-file-name { font-weight: 500; font-size: 13px; }
button.header-button.file-button { min-height: 26px; padding: 0 9px; font-size: 12px; }
.review-file-kind { font-size: 12px; color: @mason_muted; }
.review-empty-title { font-weight: 600; font-size: 14px; }
.hunk { border: 1px solid @mason_seam; border-radius: 8px; background: @card_bg_color; }
.hunk-header { padding: 4px 6px 4px 10px; border-bottom: 1px solid @mason_seam; background: alpha(@view_fg_color, 0.03); border-radius: 8px 8px 0 0; }
.hunk-title { font-size: 12px; color: @mason_muted; }
.diff-row { font-family: monospace; font-size: 12px; min-height: 22px; }
.diff-row.diff-added, .diff-row.diff-removed { color: @window_fg_color; }
.diff-row.diff-added { background: alpha(@success_color, 0.06); }
.diff-row.diff-removed { background: alpha(@error_color, 0.06); }
button.line-number { min-width: 40px; min-height: 0; padding: 0 8px 0 0; border-radius: 0; font-family: monospace; font-size: 11px; font-weight: normal; color: @mason_muted; }
button.line-number:hover { color: @accent_color; background: alpha(@accent_bg_color, 0.08); }
.diff-mark { min-width: 14px; color: @mason_muted; }
.line-comment { font-size: 12px; margin: 2px 8px 4px 54px; padding: 6px 10px; border-left: 2px solid @accent_bg_color; background: alpha(@view_fg_color, 0.03); }
.comment-box { margin: 4px 8px 8px 54px; padding: 8px; border: 1px solid @mason_seam; border-radius: 8px; background: @card_bg_color; }
.review-hint { font-size: 11px; color: @mason_muted; padding: 8px 12px; border-top: 1px solid @mason_seam; }
/* The Design tab (docs/design/design-tools.md §4): Mason's own parts around the frames; a frame's own colours stay inside it. */
.design-row { padding: 4px 12px; min-height: 36px; border-bottom: 1px solid @mason_seam; }
.design-frame-name { font-weight: 500; font-size: 13px; margin-left: 4px; }
.design-frame { border: 1px solid @mason_seam; border-radius: 4px; background: @view_bg_color; }
.design-frame-drawing { border: 2px solid @accent_bg_color; }
/* The aligned canvas (docs/design/design-canvas.md §2): its lines are drawn outside a card, so a card is exactly its page's shape. */
.design-card { border: none; box-shadow: 0 0 0 1px @mason_seam; }
.design-card:hover { outline: 2px solid @accent_bg_color; }
.design-card-drawing { outline: 2px solid @accent_bg_color; outline-offset: 2px; }
.design-more { min-height: 22px; background: linear-gradient(to bottom, transparent, alpha(black, 0.38)); transition: opacity 200ms; }
.design-card:hover .design-more { opacity: 0; }
.design-card-title { font-size: 12px; font-weight: 600; }
.design-card-row button { min-height: 18px; min-width: 0; padding: 0 4px; border: none; border-radius: 4px; box-shadow: none; font-size: 12px; font-weight: normal; }
.design-card-row button.header-button { background: none; color: @mason_muted; }
.design-card-row button.header-button:hover { background: @card_bg_color; color: @accent_color; }
.design-board-head { font-size: 14.5px; font-weight: 600; }
.design-board-count { font-size: 12.5px; color: @mason_muted; }
button.design-board-link { min-height: 0; min-width: 0; padding: 0 4px; border-radius: 4px; font-size: 12.5px; font-weight: normal; color: @accent_color; }
.design-place, button.design-slot { min-height: 0; min-width: 0; padding: 4px; border: 1.5px dashed @mason_seam; border-radius: 4px; background: none; box-shadow: none; }
button.design-slot { font-size: 12.5px; font-weight: normal; color: @mason_muted; }
button.design-slot:hover { border-color: @accent_color; color: @accent_color; }
scale.design-card-size { padding: 0 6px; }
/* Look, Match and the open page (design-canvas.md §6 to §8). */
.design-look { padding: 10px 16px 12px 16px; border: 1px solid @mason_seam; border-radius: 10px; background: @card_bg_color; box-shadow: 0 6px 20px alpha(black, 0.18); outline: none; }
.design-look-name { font-size: 12px; color: @mason_muted; }
.design-look-own { font-size: 12px; color: @mason_muted; min-height: 32px; }
.design-look scale { padding: 0 6px; }
.design-look button.header-button { min-height: 32px; padding: 0 12px; font-size: 13px; }
.design-look button.design-look-button { border: 1px solid @mason_seam; }
menubutton.design-look-well > button { min-width: 0; min-height: 0; padding: 1px; border-radius: 7px; background: none; box-shadow: none; }
.design-all-match { padding: 0 10px; font-size: 13px; color: @mason_muted; }
menubutton.design-match > button { min-height: 30px; padding: 0 10px; border-radius: 6px; font-weight: normal; color: @warning_color; }
.design-match-title { font-weight: 600; }
.design-match-detail { color: @mason_muted; }
.design-card.design-card-odd { outline: 2px solid @warning_color; outline-offset: 2px; }
.design-grip { border-radius: 6px; background: @accent_bg_color; opacity: 0.55; }
.design-grip:hover, .design-grip:focus, .design-grip-on { opacity: 1; }
.design-grip:focus-visible { outline: 2px solid @window_fg_color; outline-offset: 2px; }
.design-film { padding: 12px 0; }
button.design-film-page { min-width: 0; min-height: 0; padding: 0; border-radius: 4px; background: @view_bg_color; box-shadow: 0 0 0 1px @mason_seam; }
button.design-film-page:hover { outline: 2px solid @accent_bg_color; }
.design-caption { font-size: 12px; color: @mason_muted; }
.design-caption-drawing { font-size: 12px; color: @accent_color; }
.design-pin { min-width: 20px; min-height: 20px; border-radius: 10px; background: @accent_bg_color; color: @accent_fg_color; font-size: 11px; font-weight: 600; }
.design-knobs { padding: 4px 0 4px 12px; border-left: 1px solid @mason_seam; }
.design-variants-header { padding: 0 0 4px 0; }
.design-swatch { border-radius: 4px; border: 1px solid @mason_seam; }
.design-swatch-value { font-family: monospace; font-size: 11px; color: @mason_muted; }
/* Design round 2 (docs/design/design-live.md, boards F–N): Mason's own tokens around the frames. */
progressbar.design-progress > trough { min-height: 3px; background: transparent; border-radius: 0; }
progressbar.design-progress > trough > progress { min-height: 3px; background: @accent_bg_color; border-radius: 0; }
.design-live-row { padding: 8px 10px; border: 1px solid @mason_seam; border-radius: 8px; background: @card_bg_color; }
.design-live-row:hover { background: alpha(@view_fg_color, 0.035); }
.design-live-title { font-weight: 500; }
.design-thumb { border: 1px solid @mason_seam; border-radius: 3px; background: @view_bg_color; }
.design-writing-note { font-size: 0.95em; background: @view_bg_color; border-radius: 6px; padding: 4px 10px; }
.design-writing-note-small { font-size: 0.6em; background: @view_bg_color; border-radius: 3px; padding: 1px 3px; }
.design-check-ok { font-size: 12px; color: @success_color; }
.design-check-none { font-size: 12px; color: @mason_muted; }
.design-check-issues { font-size: 12px; color: @warning_color; }
button.design-issues { min-height: 20px; padding: 0 8px; border-radius: 999px; font-size: 12px; color: @warning_color; background: alpha(@warning_color, 0.12); box-shadow: none; }
.design-missing-link { font-size: 12px; color: @warning_color; }
.design-bar { padding: 8px 10px; border: 1px solid @mason_seam; border-radius: 10px; background: @card_bg_color; }
.design-bar-title { font-weight: 600; }
.design-section { font-size: 11px; font-weight: 600; color: @mason_muted; letter-spacing: 0.04em; }
.design-prop-name { font-size: 12px; color: @mason_muted; }
.design-prop-value { font-family: monospace; font-size: 12px; }
.design-prop-old { font-family: monospace; font-size: 11px; color: @mason_muted; text-decoration-line: line-through; }
.design-token { font-family: monospace; font-size: 12px; color: @accent_color; }
.design-number { min-width: 20px; min-height: 20px; border-radius: 10px; background: @accent_bg_color; color: @accent_fg_color; font-size: 11px; font-weight: 600; }
.design-kind { padding: 0 8px; border-radius: 999px; font-size: 11px; background: alpha(@view_fg_color, 0.06); color: @mason_muted; }
.design-kind-colour { background: alpha(@accent_bg_color, 0.14); color: @accent_color; }
.design-kind-missing { background: alpha(@error_color, 0.12); color: @error_color; }
.design-kind-size, .design-kind-position { background: alpha(@warning_color, 0.14); color: @warning_color; }
.design-diff-row { padding: 6px 4px; border-bottom: 1px solid alpha(@view_fg_color, 0.05); }
.design-review-row { padding: 6px 2px; border-bottom: 1px solid alpha(@view_fg_color, 0.05); }
.design-review-dropped { opacity: 0.45; }
.design-version { padding: 4px; border: 1px solid @mason_seam; border-radius: 6px; background: @card_bg_color; }
.design-version-selected { border: 2px solid @accent_bg_color; }
.design-now { padding: 0 6px; border-radius: 999px; font-size: 10px; font-weight: 600; background: @accent_bg_color; color: @accent_fg_color; }
.design-dot { min-width: 8px; min-height: 8px; border-radius: 4px; background: alpha(@view_fg_color, 0.2); }
.design-dot-here { background: @accent_bg_color; }
.design-choice { min-height: 26px; padding: 0 10px; border-radius: 999px; font-size: 12px; }
.design-choice-on { background: alpha(@accent_bg_color, 0.14); color: @accent_color; box-shadow: inset 0 0 0 1px @accent_bg_color; }
.design-pen-on { background: alpha(@accent_bg_color, 0.14); color: @accent_color; }
/* A reply's SVG on a white sheet, so a picture drawn for paper reads in dark mode too. */
.svg-sheet { background: white; border: 1px solid @mason_seam; border-radius: 4px; box-shadow: 0 1px 3px alpha(black, 0.12); padding: 0; }
/* Steps under the "Worked …" line (board S1). */
.worked-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 10px; }
.worked-card-header { min-height: 34px; padding: 0 6px; border-bottom: 1px solid alpha(@view_fg_color, 0.05); }
.worked-card-header button.worked-line { border-color: transparent; background: transparent; }
.step-list { padding: 4px 0; }
button.step-row { min-height: 30px; padding: 0 12px; border-radius: 0; font-weight: normal; background: transparent; box-shadow: none; }
button.step-row:hover { background: alpha(@view_fg_color, 0.035); }
.step-chevron { font-size: 10px; color: @mason_muted; min-width: 10px; }
.step-glyph { font-family: monospace; font-size: 12px; color: @mason_muted; min-width: 18px; }
.step-glyph-good { color: @success_color; }
.step-glyph-bad { color: @error_color; }
.step-glyph-command { font-weight: 600; }
.step-label { font-size: 13px; }
.step-detail { font-size: 12px; color: @mason_muted; font-family: monospace; }
.step-detail-good { color: @success_color; }
.step-detail-bad { color: @error_color; }
.step-body { padding: 2px 12px 10px 40px; }
.step-diff { border: 1px solid @mason_seam; border-radius: 8px; background: @card_bg_color; }
.step-diff-row { font-family: monospace; font-size: 12px; min-height: 20px; }
.step-diff-row.step-added { background: alpha(@success_color, 0.07); }
.step-diff-row.step-removed { background: alpha(@error_color, 0.07); }
.step-line-number { min-width: 34px; padding-right: 8px; color: @mason_muted; font-size: 11px; }
.step-line-text { font-family: monospace; font-size: 12px; }
.step-diff-footer { padding: 4px 10px; border-top: 1px solid alpha(@view_fg_color, 0.05); font-size: 12px; color: @mason_muted; }
.step-diff-footer button { font-size: 12px; color: @accent_color; padding: 0 4px; min-height: 0; font-weight: normal; background: none; box-shadow: none; }
.step-terminal { background: #1F1D1A; border-radius: 8px; padding: 10px 12px; }
.step-terminal label { font-family: monospace; font-size: 12px; color: #E8E4DE; }
.step-terminal .step-terminal-command { color: #FFFFFF; }
.step-terminal .step-terminal-output { color: alpha(#E8E4DE, 0.8); }
.step-terminal .step-note { color: alpha(#E8E4DE, 0.6); }
.step-file-name { font-family: monospace; font-size: 12px; color: @mason_muted; }
.step-output { font-family: monospace; font-size: 12px; }
.step-note { font-size: 12px; color: @mason_muted; }
/* Your message: Copy · Edit · Rewind to here under it, and the rewind dialog (board Rewind). */
.request-actions { margin-top: 2px; }
button.request-action { min-height: 22px; padding: 0 6px; font-size: 12px; font-weight: normal; color: @mason_muted; background: none; box-shadow: none; }
button.request-action:hover { color: @window_fg_color; background: alpha(@view_fg_color, 0.05); }
.rewind-hint { font-size: 11px; color: @mason_muted; }
.rewind-title { font-weight: 600; font-size: 16px; }
.rewind-quote { font-size: 13px; color: @mason_muted; }
.rewind-heading { font-size: 11px; font-weight: 600; color: @mason_muted; margin-top: 4px; }
checkbutton.rewind-choice { border: 1px solid @mason_seam; border-radius: 8px; padding: 8px 10px; }
checkbutton.rewind-choice:checked { border-color: @accent_bg_color; background: alpha(@accent_bg_color, 0.05); }
.rewind-choice-title { font-size: 13px; font-weight: 500; }
.rewind-choice-detail { font-size: 12px; color: @mason_muted; }
.rewind-chip { font-family: monospace; font-size: 12px; padding: 3px 8px; border-radius: 6px; background: alpha(@view_fg_color, 0.05); }
.rewind-chip-removed { color: @error_color; }
.rewind-chip-added { color: @success_color; }
.rewind-note { font-size: 12px; color: @mason_muted; }
/* The Changes filter (board ChangesThisRun). */
.changes-filter { padding: 10px 12px; border-bottom: 1px solid @mason_seam; }
.changes-caption { font-size: 12px; color: @mason_muted; }
/* Rich replies (boards V1–V3): every block in a card with a 34 px header and word buttons. */
.block-card { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 10px; }
.block-card.block-showing { border-color: alpha(@accent_bg_color, 0.6); }
.block-header { min-height: 34px; padding: 0 6px 0 12px; border-bottom: 1px solid alpha(@view_fg_color, 0.05); }
.block-title { font-size: 12px; color: @mason_muted; }
.block-title-mono { font-family: monospace; }
button.block-button { min-height: 24px; padding: 0 8px; font-size: 12px; font-weight: normal; color: @mason_muted; background: none; box-shadow: none; border-radius: 5px; }
button.block-button:hover { color: @window_fg_color; background: alpha(@view_fg_color, 0.05); }
.block-showing-note { font-size: 12px; color: @accent_color; padding: 0 8px; }
.block-table { padding: 0; }
.table-head { font-size: 12px; font-weight: 600; color: @window_fg_color; padding: 7px 12px; background: alpha(@view_fg_color, 0.025); }
.block-card label { line-height: 1.25; }
.table-cell { font-size: 13px; padding: 5px 12px; font-feature-settings: "tnum"; }
separator.table-rule { min-height: 1px; margin: 0; background: alpha(@view_fg_color, 0.06); }
button.table-sort { min-height: 0; padding: 0; font-size: 12px; font-weight: 600; color: @window_fg_color; background: none; box-shadow: none; }
.block-footer { min-height: 30px; padding: 0 12px; border-top: 1px solid alpha(@view_fg_color, 0.05); }
.block-footer-text { font-size: 12px; color: @mason_muted; }
.block-footer button { font-size: 12px; color: @accent_color; padding: 0 4px; min-height: 0; font-weight: normal; background: none; box-shadow: none; }
.block-note { font-size: 12px; color: @mason_muted; padding: 8px 12px 0 12px; }
.code-body + .block-note { padding: 0 12px 10px 12px; }
.block-drawing { padding: 10px 12px; }
.block-picture { padding: 10px 12px; }
.code-body { padding: 10px 12px; }
.code-text { font-family: monospace; font-size: 12.5px; }
.file-row { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 10px; padding: 8px 8px 8px 10px; }
.file-badge { font-family: monospace; font-size: 10px; font-weight: 600; text-transform: uppercase; color: @accent_color; background: alpha(@accent_bg_color, 0.1); border-radius: 5px; padding: 3px 6px; }
.file-row-name { font-family: monospace; font-size: 13px; }
.file-row-detail { font-size: 12px; color: @mason_muted; }
/* Preview: the picker, then the item (board VisualsOpen). */
.preview-picker { padding: 0 0 4px 0; }
menubutton.preview-pick > button { min-height: 30px; padding: 0 10px; border-radius: 6px; font-weight: normal; box-shadow: none; border: 1px solid @mason_seam; background: @card_bg_color; }
.preview-section { font-size: 11px; font-weight: 600; color: @mason_muted; margin: 8px 4px 2px 4px; }
button.preview-choice { min-height: 30px; padding: 0 8px; border-radius: 6px; font-weight: normal; }
.preview-kind { font-size: 12px; color: @mason_muted; }
button.preview-choice.preview-choice-current { background: alpha(@accent_bg_color, 0.08); }
.preview-tools { min-height: 34px; }
.preview-title { font-weight: 600; font-size: 14px; }
.preview-caption { font-size: 12px; color: @mason_muted; }
.preview-body { background: @card_bg_color; border: 1px solid @mason_seam; border-radius: 10px; padding: 12px; }
separator.panel-seam { min-width: 7px; background: none; background-image: linear-gradient(to right, transparent 3px, @mason_seam 3px, @mason_seam 4px, transparent 4px); }
separator.panel-seam.panel-seam-bare { background-image: none; }
separator.panel-seam:hover, separator.panel-seam:focus-visible { background-image: linear-gradient(to right, transparent 2px, alpha(@accent_bg_color, 0.7) 2px, alpha(@accent_bg_color, 0.7) 5px, transparent 5px); outline: none; }
)css";

Glib::RefPtr<Gtk::CssProvider> palette() {
    static Glib::RefPtr<Gtk::CssProvider> provider = Gtk::CssProvider::create();
    return provider;
}

const theme::Family*& current_family() {
    static const theme::Family* chosen = nullptr;
    if (!chosen) chosen = &theme::saved(mason::data_home());
    return chosen;
}

void apply_palette() {
    AdwStyleManager* manager = adw_style_manager_get_default();
    if (adw_style_manager_get_high_contrast(manager)) palette()->load_from_data(kHighContrast);
    else palette()->load_from_data(palette_css(family(), adw_style_manager_get_dark(manager)));
}

void apply_choice(Appearance choice) {
    adw_style_manager_set_color_scheme(adw_style_manager_get_default(),
                                       choice == Appearance::Light ? ADW_COLOR_SCHEME_FORCE_LIGHT : choice == Appearance::Dark ? ADW_COLOR_SCHEME_FORCE_DARK : ADW_COLOR_SCHEME_DEFAULT);
}

/// Pose stills at one height, kept so a status row can switch poses without reading the file again.
Glib::RefPtr<Gdk::Texture> pose_texture(const std::string& name, int height) {
    static std::map<std::pair<std::string, int>, Glib::RefPtr<Gdk::Texture>> cache;
    const auto key = std::make_pair(name, height);
    if (const auto found = cache.find(key); found != cache.end()) return found->second;
    Glib::RefPtr<Gdk::Texture> texture;
    try {
        texture = Gdk::Texture::create_for_pixbuf(Gdk::Pixbuf::create_from_resource(std::string(kResources) + "poses/" + name + ".png", -1, height, true));
    } catch (const Glib::Error&) {
        // A missing still leaves an empty picture; the words beside it still say the state.
    }
    cache[key] = texture;
    return texture;
}

}  // namespace

std::string palette_css(const theme::Family& chosen, bool dark) {
    using theme::hex;
    using theme::mix;
    const theme::Tokens& t = chosen.tokens(dark);
    const Status status = dark ? kDarkStatus : kLightStatus;
    const uint32_t white = 0xFFFFFF, black = 0x000000;
    const uint32_t muted = mix(t.text, t.background, dark ? 0.22 : 0.28);
    // Hover is darker in light; in dark it moves toward the background.
    const uint32_t hover = dark ? mix(t.accent, t.background, 0.10) : mix(t.accent, black, 0.10);
    const uint32_t pressed = dark ? mix(t.accent, t.background, 0.20) : mix(t.accent, black, 0.20);
    const uint32_t raised = dark ? t.card : mix(t.background, white, 0.5);
    const std::string shade = dark ? "rgba(0, 0, 0, 0.36)" : rgba(t.text, 0.08);
    std::string css;
    auto define = [&css](const std::string& name, const std::string& value) { css += "@define-color " + name + " " + value + ";\n"; };
    define("accent_bg_color", hex(t.accent));
    define("accent_fg_color", hex(t.on_accent));
    define("accent_color", hex(t.accent));
    define("window_bg_color", hex(t.background));
    define("window_fg_color", hex(t.text));
    define("view_bg_color", hex(t.background));
    define("view_fg_color", hex(t.text));
    define("headerbar_bg_color", hex(t.background));
    define("headerbar_fg_color", hex(t.text));
    define("headerbar_border_color", hex(t.text));
    define("headerbar_backdrop_color", hex(t.background));
    define("headerbar_shade_color", shade);
    define("headerbar_darker_shade_color", shade);
    define("sidebar_bg_color", hex(t.pane));
    define("sidebar_fg_color", hex(t.text));
    define("sidebar_backdrop_color", hex(t.pane));
    define("sidebar_shade_color", shade);
    define("secondary_sidebar_bg_color", hex(t.pane));
    define("secondary_sidebar_fg_color", hex(t.text));
    define("secondary_sidebar_backdrop_color", hex(t.pane));
    define("secondary_sidebar_shade_color", shade);
    define("card_bg_color", hex(t.card));
    define("card_fg_color", hex(t.text));
    define("card_shade_color", shade);
    define("popover_bg_color", hex(raised));
    define("popover_fg_color", hex(t.text));
    define("popover_shade_color", shade);
    define("dialog_bg_color", hex(dark ? t.pane : t.background));
    define("dialog_fg_color", hex(t.text));
    define("thumbnail_bg_color", hex(t.card));
    define("thumbnail_fg_color", hex(t.text));
    define("shade_color", shade);
    define("success_color", hex(status.success));
    define("warning_color", hex(status.caution));
    define("error_color", hex(status.critical));
    define("destructive_color", hex(status.critical));
    define("mason_muted", hex(muted));
    define("mason_seam", hex(t.line));
    define("mason_pane", hex(t.pane));
    define("mason_fit_good", hex(status.success));
    define("mason_fit_tight", hex(status.caution));
    define("mason_fit_over", hex(status.critical));
    define("mason_accent_hover", hex(hover));
    define("mason_accent_pressed", hex(pressed));
    return css;
}

Appearance appearance() {
    const std::string saved = theme::saved_mode(mason::data_home());
    return saved == "light" ? Appearance::Light : saved == "dark" ? Appearance::Dark : Appearance::System;
}

sigc::signal<void()>& appearance_changed() {
    static sigc::signal<void()> signal;
    return signal;
}

void set_appearance(Appearance choice) {
    try {
        theme::save_mode(mason::data_home(), choice == Appearance::Light ? "light" : choice == Appearance::Dark ? "dark" : "system");
    } catch (const std::exception&) {
        // The choice still applies to this run.
    }
    apply_choice(choice);
    appearance_changed().emit();
}

const theme::Family& family() { return *current_family(); }

void set_family(const theme::Family& chosen) {
    current_family() = &chosen;
    try {
        theme::save(mason::data_home(), chosen);
    } catch (const std::exception&) {
        // The choice still applies to this run.
    }
    apply_palette();
    appearance_changed().emit();
}

void install_style() {
    const auto display = Gdk::Display::get_default();
    auto widgets = Gtk::CssProvider::create();
    widgets->load_from_data(kWidgets);
    // The palette goes above the theme's own colour definitions; the widget styles go above that.
    Gtk::StyleContext::add_provider_for_display(display, palette(), GTK_STYLE_PROVIDER_PRIORITY_APPLICATION);
    Gtk::StyleContext::add_provider_for_display(display, widgets, GTK_STYLE_PROVIDER_PRIORITY_APPLICATION + 1);
    apply_choice(appearance());
    apply_palette();
    AdwStyleManager* manager = adw_style_manager_get_default();
    g_signal_connect(manager, "notify::dark", G_CALLBACK(+[](GObject*, GParamSpec*, gpointer) { apply_palette(); }), nullptr);
    g_signal_connect(manager, "notify::high-contrast", G_CALLBACK(+[](GObject*, GParamSpec*, gpointer) { apply_palette(); }), nullptr);
}

std::string pose_for_tool(const std::string& tool) {
    if (tool.empty()) return pose::planning;
    const std::string name = mason::to_lower(tool);
    // Asking the user: listening for a question, awaiting approval for an access level (docs/design/asks.md).
    if (name == "ask_user") return pose::listening;
    if (name == "request_access") return pose::approval;
    auto has = [&name](std::initializer_list<const char*> words) {
        for (const char* word : words) {
            if (name.find(word) != std::string::npos) return true;
        }
        return false;
    };
    if (has({"edit", "replace", "create", "write", "delete", "rename", "move", "patch"})) return pose::editing;
    if (has({"run_", "shell", "check", "review", "test", "browser", "build", "verify", "workflow", "preview"})) return pose::checks;
    if (has({"read", "open", "list", "search", "find", "grep", "symbol", "definition", "reference", "documentation", "skill"})) return pose::reading;
    return pose::planning;
}

PoseView::PoseView() {
    set_halign(Gtk::Align::CENTER);
    set_valign(Gtk::Align::CENTER);
}

void PoseView::show(const std::string& name, int height, const std::string& meaning) {
    // Read at twice the height so the still stays sharp on a high-density screen.
    texture_ = pose_texture(name, height * 2);
    height_ = height;
    width_ = texture_ && texture_->get_height() > 0 ? static_cast<int>(std::lround(static_cast<double>(texture_->get_width()) * height / texture_->get_height())) : height;
    gtk_accessible_update_property(GTK_ACCESSIBLE(gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, ("Mason Agent: " + meaning).c_str(), -1);
    queue_resize();
    queue_draw();
}

Gtk::SizeRequestMode PoseView::get_request_mode_vfunc() const { return Gtk::SizeRequestMode::CONSTANT_SIZE; }

void PoseView::measure_vfunc(Gtk::Orientation orientation, int, int& minimum, int& natural, int& minimum_baseline, int& natural_baseline) const {
    minimum = natural = orientation == Gtk::Orientation::HORIZONTAL ? width_ : height_;
    minimum_baseline = natural_baseline = -1;
}

void PoseView::snapshot_vfunc(const Glib::RefPtr<Gtk::Snapshot>& snapshot) {
    if (!texture_) return;
    // Centred in whatever room the widget was given; drawn at its own size.
    const graphene_rect_t area = GRAPHENE_RECT_INIT(static_cast<float>((get_width() - width_) / 2), static_cast<float>((get_height() - height_) / 2), static_cast<float>(width_), static_cast<float>(height_));
    gtk_snapshot_append_texture(snapshot->gobj(), texture_->gobj(), &area);
}

void set_pose(PoseView& view, const std::string& name, int height, const std::string& meaning) { view.show(name, height, meaning); }

PoseView* pose_picture(const std::string& name, int height, const std::string& meaning) {
    auto* view = Gtk::make_managed<PoseView>();
    view->show(name, height, meaning);
    return view;
}

Gtk::Image* app_icon(int size) {
    auto* image = Gtk::make_managed<Gtk::Image>();
    image->set_from_resource(std::string(kResources) + "icon.png");
    image->set_pixel_size(size);
    gtk_accessible_update_property(GTK_ACCESSIBLE(image->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, "Mason Agent", -1);
    return image;
}

Gtk::Widget* problem_notice(const std::string& name, const std::string& title, const std::string& detail) {
    const bool attention = name == pose::attention;
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 20);
    box->add_css_class("problem-notice");
    box->append(*pose_picture(name, 88, attention ? "needs your attention" : "something went wrong"));
    auto* text = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 4);
    text->set_valign(Gtk::Align::CENTER);
    text->set_hexpand(true);
    auto* heading = Gtk::make_managed<Gtk::Label>(title);
    heading->set_xalign(0);
    heading->set_wrap(true);
    heading->add_css_class("notice-title");
    text->append(*heading);
    if (!detail.empty()) {
        auto* body = Gtk::make_managed<Gtk::Label>(detail);
        body->set_xalign(0);
        body->set_wrap(true);
        body->add_css_class("dim-label");
        text->append(*body);
    }
    box->append(*text);
    return box;
}

Gtk::Widget* speaker(bool mason) {
    auto* row = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::HORIZONTAL, 10);
    if (mason) {
        row->append(*app_icon(28));
        auto* name = Gtk::make_managed<Gtk::Label>("Mason Agent");
        name->add_css_class("speaker-name");
        row->append(*name);
    } else {
        auto* icon = Gtk::make_managed<Gtk::Image>();
        icon->set_from_icon_name("avatar-default-symbolic");
        icon->add_css_class("you-avatar");
        icon->set_size_request(28, 28);
        row->append(*icon);
        auto* name = Gtk::make_managed<Gtk::Label>("You");
        name->add_css_class("speaker-you");
        row->append(*name);
    }
    return row;
}

Gtk::Widget* message_body(Gtk::Widget& content) {
    auto* box = Gtk::make_managed<Gtk::Box>(Gtk::Orientation::VERTICAL, 8);
    box->set_margin_start(38);
    box->append(content);
    return box;
}

Gtk::Separator* panel_seam(const std::string& name, std::function<void(double)> moved, std::function<void()> finished, std::function<void()> reset) {
    auto* seam = Gtk::make_managed<Gtk::Separator>(Gtk::Orientation::VERTICAL);
    seam->add_css_class("panel-seam");
    seam->set_focusable(true);
    gtk_widget_set_cursor_from_name(GTK_WIDGET(seam->gobj()), "col-resize");
    seam->set_tooltip_text(name);
    gtk_accessible_update_property(GTK_ACCESSIBLE(seam->gobj()), GTK_ACCESSIBLE_PROPERTY_LABEL, name.c_str(),
                                   GTK_ACCESSIBLE_PROPERTY_DESCRIPTION, "Drag, or press Left and Right, to change the width. Double-click to reset.", -1);
    // Each change is measured in the window's coordinates: the seam itself moves as the width follows the pointer.
    auto last = std::make_shared<double>(0);
    auto drag = Gtk::GestureDrag::create();
    const auto pointer = [seam, drag](double offset) {
        double x = 0, y = 0;
        drag->get_start_point(x, y);
        graphene_point_t from = GRAPHENE_POINT_INIT(static_cast<float>(x + offset), static_cast<float>(y));
        graphene_point_t to;
        Gtk::Widget* root = dynamic_cast<Gtk::Widget*>(seam->get_root());
        if (!root || !gtk_widget_compute_point(GTK_WIDGET(seam->gobj()), GTK_WIDGET(root->gobj()), &from, &to)) return x + offset;
        return static_cast<double>(to.x);
    };
    drag->signal_drag_begin().connect([last, pointer](double, double) { *last = pointer(0); });
    drag->signal_drag_update().connect([last, pointer, moved](double offset, double) {
        const double x = pointer(offset);
        if (x != *last) moved(x - *last);
        *last = x;
    });
    drag->signal_drag_end().connect([finished](double, double) { finished(); });
    seam->add_controller(drag);
    auto click = Gtk::GestureClick::create();
    // A press focuses the seam, so Left and Right go on from where the pointer left it.
    click->signal_pressed().connect([seam, reset](int presses, double, double) {
        seam->grab_focus();
        if (presses == 2) reset();
    });
    seam->add_controller(click);
    auto keys = Gtk::EventControllerKey::create();
    keys->signal_key_pressed().connect([moved, finished](guint key, guint, Gdk::ModifierType) {
        if (key != GDK_KEY_Left && key != GDK_KEY_Right && key != GDK_KEY_KP_Left && key != GDK_KEY_KP_Right) return false;
        moved(key == GDK_KEY_Left || key == GDK_KEY_KP_Left ? -16 : 16);
        finished();
        return true;
    }, false);
    seam->add_controller(keys);
    return seam;
}

}  // namespace mason::app
