//! GPUI rendering for the workbench: top bar, game rail, 4-step detail pane, status bar and
//! modal overlays for ConfirmDialog and AddGameDialog.

use super::*;
use fling_core::localization::{f, t};
use fling_core::model::GameId;
use gpui::prelude::*;
use gpui::{
    App, Div, ElementId, FontWeight, MouseButton, MouseDownEvent, SharedString, Stateful, div, px,
    relative, rgb, rgba,
};

use crate::theme::{self, Palette};

struct TooltipView {
    text: SharedString,
    palette: Palette,
}

impl Render for TooltipView {
    fn render(&mut self, _window: &mut Window, _cx: &mut Context<Self>) -> impl IntoElement {
        let p = self.palette;
        div()
            .px(px(8.))
            .py(px(4.))
            .rounded(px(5.))
            .border_1()
            .border_color(rgb(p.border_strong))
            .bg(rgb(p.top_bar))
            .text_color(rgb(p.text))
            .text_size(px(12.))
            .child(self.text.clone())
    }
}

trait TooltipExt {
    fn with_tooltip(self, text: Option<String>, p: &Palette) -> Self;
}

impl TooltipExt for Stateful<Div> {
    fn with_tooltip(self, text: Option<String>, p: &Palette) -> Self {
        match text {
            Some(text) => {
                let palette = *p;
                self.tooltip(move |_window, cx| {
                    let view_text = SharedString::from(text.clone());
                    gpui::AnyView::from(cx.new(|_| TooltipView {
                        text: view_text,
                        palette,
                    }))
                })
            }
            None => self,
        }
    }
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum BtnKind {
    Normal,
    Primary,
    Ghost,
    DangerGhost,
    Icon,
    RowIcon,
    DangerRowIcon,
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum PillKind {
    Normal,
    Ok,
    Attention,
}

fn styled_button(
    id: impl Into<ElementId>,
    p: &Palette,
    kind: BtnKind,
    enabled: bool,
    on_click: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
) -> Stateful<Div> {
    let p = *p;
    let mut el = div()
        .id(id)
        .flex()
        .items_center()
        .justify_center()
        .rounded(px(7.))
        .border_1()
        .text_size(px(13.))
        .font_weight(FontWeight::MEDIUM);
    match kind {
        BtnKind::Normal => {
            el = el
                .px(px(13.))
                .py(px(7.))
                .min_h(px(33.))
                .bg(rgb(p.control))
                .border_color(rgb(p.border_strong))
                .text_color(rgb(p.text));
            if enabled {
                el = el
                    .cursor_pointer()
                    .hover(move |s| {
                        s.bg(rgb(p.control_hover)).border_color(rgb(p.action))
                    })
                    .active(move |s| s.bg(rgb(p.control_pressed)));
            }
        }
        BtnKind::Primary => {
            el = el
                .px(px(13.))
                .py(px(7.))
                .min_h(px(33.))
                .bg(rgb(p.action_fill))
                .border_color(rgb(p.action_fill))
                .text_color(rgb(p.on_action))
                .font_weight(FontWeight::SEMIBOLD);
            if enabled {
                el = el
                    .cursor_pointer()
                    .hover(move |s| {
                        s.bg(rgb(p.action_fill_hover))
                            .border_color(rgb(p.action_fill_hover))
                    })
                    .active(move |s| s.bg(rgb(p.action_fill_pressed)));
            }
        }
        BtnKind::Ghost => {
            el = el
                .px(px(9.))
                .py(px(5.))
                .min_h(px(28.))
                .bg(rgba(0x00000000))
                .border_color(rgba(0x00000000))
                .text_color(rgb(p.muted))
                .font_weight(FontWeight::NORMAL);
            if enabled {
                el = el.cursor_pointer().hover(move |s| {
                    s.bg(rgb(p.ghost_hover))
                        .border_color(rgb(p.border))
                        .text_color(rgb(p.text))
                });
            }
        }
        BtnKind::DangerGhost => {
            el = el
                .px(px(9.))
                .py(px(5.))
                .min_h(px(28.))
                .bg(rgba(0x00000000))
                .border_color(rgba(0x00000000))
                .text_color(rgb(p.muted))
                .font_weight(FontWeight::NORMAL);
            if enabled {
                el = el.cursor_pointer().hover(move |s| {
                    s.bg(rgb(p.danger_surface))
                        .border_color(rgb(p.danger_border))
                        .text_color(rgb(p.danger))
                });
            }
        }
        BtnKind::Icon => {
            el = el
                .px(px(8.))
                .py(px(8.))
                .min_w(px(35.))
                .min_h(px(33.))
                .bg(rgb(p.control))
                .border_color(rgb(p.border_strong))
                .text_color(rgb(p.text));
            if enabled {
                el = el.cursor_pointer().hover(move |s| {
                    s.bg(rgb(p.control_hover)).border_color(rgb(p.action))
                });
            }
        }
        BtnKind::RowIcon => {
            el = el
                .flex_none()
                .px(px(5.))
                .py(px(5.))
                .min_w(px(26.))
                .min_h(px(26.))
                .rounded(px(6.))
                .bg(rgba(0x00000000))
                .border_color(rgba(0x00000000))
                .text_color(rgb(p.muted))
                .font_weight(FontWeight::NORMAL);
            if enabled {
                el = el.cursor_pointer().hover(move |s| {
                    s.bg(rgb(p.ghost_hover)).border_color(rgb(p.border))
                });
            }
        }
        BtnKind::DangerRowIcon => {
            el = el
                .flex_none()
                .px(px(5.))
                .py(px(5.))
                .min_w(px(26.))
                .min_h(px(26.))
                .rounded(px(6.))
                .bg(rgba(0x00000000))
                .border_color(rgba(0x00000000))
                .text_color(rgb(p.muted))
                .font_weight(FontWeight::NORMAL);
            if enabled {
                el = el.cursor_pointer().hover(move |s| {
                    s.bg(rgb(p.danger_surface))
                        .border_color(rgb(p.danger_border))
                        .text_color(rgb(p.danger))
                });
            }
        }
    }
    if enabled {
        el = el.on_click(on_click);
    } else {
        el = el.opacity(0.45).cursor_default();
    }
    el
}

fn pill(p: &Palette, kind: PillKind) -> Div {
    let (bg, border) = match kind {
        PillKind::Normal => (p.badge, p.border),
        PillKind::Ok => (p.success_surface, p.success_border),
        PillKind::Attention => (p.attention_surface, p.attention_border),
    };
    div()
        .flex()
        .items_center()
        .gap(px(4.))
        .px(px(6.))
        .py(px(2.))
        .rounded(px(5.))
        .border_1()
        .border_color(rgb(border))
        .bg(rgb(bg))
}

fn panel(p: &Palette, background: u32) -> Div {
    div()
        .w_full()
        .flex()
        .flex_col()
        .gap(px(12.))
        .p(px(18.))
        .rounded(px(10.))
        .border_1()
        .border_color(rgb(p.border))
        .bg(rgb(background))
}

fn section(title: String, p: &Palette) -> Div {
    div()
        .text_size(px(13.))
        .font_weight(FontWeight::SEMIBOLD)
        .text_color(rgb(p.text))
        .child(SharedString::from(title))
}

fn muted(text: String, p: &Palette, size: f32) -> Div {
    div()
        .text_size(px(size))
        .text_color(rgb(p.muted))
        .whitespace_normal()
        .child(SharedString::from(text))
}

fn mono(text: String, p: &Palette) -> Div {
    div()
        .flex_1()
        .min_w(px(0.))
        .font_family("DejaVu Sans Mono")
        .text_size(px(12.5))
        .text_color(rgb(p.text))
        .whitespace_normal()
        .child(SharedString::from(text))
}

fn divider(p: &Palette) -> Div {
    div().w_full().h(px(1.)).bg(rgb(p.border)).my(px(2.))
}

fn text_input(
    id: impl Into<ElementId>,
    value: &str,
    placeholder: &str,
    focused: bool,
    p: &Palette,
    enabled: bool,
    on_focus: impl Fn(&MouseDownEvent, &mut Window, &mut App) + 'static,
) -> Stateful<Div> {
    let p = *p;
    let mut el = div()
        .id(id)
        .flex()
        .flex_row()
        .items_center()
        .gap(px(4.))
        .px(px(11.))
        .py(px(7.))
        .min_h(px(35.))
        .rounded(px(7.))
        .border_1()
        .border_color(rgb(if focused { p.action } else { p.border_strong }))
        .bg(rgb(p.input));
    if value.is_empty() {
        el = el.child(
            div()
                .flex_1()
                .min_w(px(0.))
                .text_size(px(13.5))
                .text_color(rgb(p.muted))
                .whitespace_nowrap()
                .overflow_hidden()
                .text_ellipsis()
                .child(SharedString::from(placeholder.to_string())),
        );
    } else {
        el = el.child(
            div()
                .flex_1()
                .min_w(px(0.))
                .text_size(px(13.5))
                .text_color(rgb(p.text))
                .whitespace_nowrap()
                .overflow_hidden()
                .text_ellipsis()
                .child(SharedString::from(value.to_string())),
        );
    }
    if focused {
        el = el.child(div().flex_none().w(px(1.5)).h(px(16.)).bg(rgb(p.action)).rounded(px(1.)));
    }
    if enabled {
        el = el
            .cursor_text()
            .hover(move |s| s.border_color(rgb(p.action)))
            .on_mouse_down(MouseButton::Left, on_focus);
    } else {
        el = el.opacity(0.5).cursor_default();
    }
    el
}

fn field(label: String, p: &Palette, control: impl IntoElement) -> Div {
    div()
        .flex()
        .flex_col()
        .gap(px(4.))
        .child(div().text_size(px(12.)).text_color(rgb(p.muted)).child(SharedString::from(label)))
        .child(control)
}

fn radio_row(
    id: impl Into<ElementId>,
    label: String,
    selected: bool,
    p: &Palette,
    on_click: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
) -> Stateful<Div> {
    let p = *p;
    div()
        .id(id)
        .flex()
        .items_center()
        .gap(px(7.))
        .cursor_pointer()
        .on_click(on_click)
        .child(
            div()
                .flex_none()
                .size(px(16.))
                .rounded(px(8.))
                .border_1()
                .border_color(rgb(if selected { p.action } else { p.border_strong }))
                .bg(rgb(if selected { p.selection } else { p.input }))
                .flex()
                .items_center()
                .justify_center()
                .when(selected, |d| {
                    d.child(div().size(px(7.)).rounded(px(4.)).bg(rgb(p.action)))
                }),
        )
        .child(div().text_size(px(13.)).text_color(rgb(p.text)).child(SharedString::from(label)))
}

fn combo_display(
    id: impl Into<ElementId>,
    text: String,
    p: &Palette,
    on_click: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
) -> Stateful<Div> {
    let p = *p;
    div()
        .id(id)
        .w_full()
        .flex()
        .items_center()
        .justify_between()
        .gap(px(8.))
        .px(px(11.))
        .py(px(7.))
        .min_h(px(33.))
        .rounded(px(7.))
        .border_1()
        .border_color(rgb(p.border_strong))
        .bg(rgb(p.input))
        .cursor_pointer()
        .hover(move |s| s.border_color(rgb(p.action)))
        .on_click(on_click)
        .child(
            div()
                .flex_1()
                .min_w(px(0.))
                .text_size(px(13.))
                .text_color(rgb(p.text))
                .overflow_hidden()
                .whitespace_nowrap()
                .text_ellipsis()
                .child(SharedString::from(text)),
        )
        .child(div().flex_none().text_size(px(11.)).text_color(rgb(p.muted)).child("▾"))
}

fn dropdown_row(
    id: impl Into<ElementId>,
    label: String,
    selected: bool,
    p: &Palette,
    on_click: impl Fn(&ClickEvent, &mut Window, &mut App) + 'static,
) -> Stateful<Div> {
    let p = *p;
    div()
        .id(id)
        .w_full()
        .flex_none()
        .px(px(10.))
        .py(px(7.))
        .rounded(px(6.))
        .bg(rgb(if selected { p.selection } else { p.input }))
        .cursor_pointer()
        .hover(move |s| s.bg(rgb(p.row_hover)))
        .on_click(on_click)
        .child(
            div()
                .text_size(px(13.))
                .text_color(rgb(p.text))
                .overflow_hidden()
                .whitespace_nowrap()
                .text_ellipsis()
                .child(SharedString::from(label)),
        )
}

impl Workbench {
    fn primary_action_clicked(&mut self, cx: &mut Context<Self>) {
        if self.busy {
            return;
        }
        match self.primary_action_kind {
            PrimaryActionKind::RunTrainer => self.run_trainer_async(cx),
            PrimaryActionKind::Download => self.download_selected_async(cx),
            PrimaryActionKind::Search => self.search_fling_async(false, cx),
        }
    }

    fn render_top_bar(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let badge = localization::Localization::current().short_badge();
        let next_language = localization::Localization::current()
            .next_language()
            .native_name;
        let language_tip = f("topbar.language.tooltip", &[("next", &next_language)]);
        let theme_tip = t(if self.theme == "light" {
            "topbar.theme.tooltip_dark"
        } else {
            "topbar.theme.tooltip_light"
        });
        let theme_glyph = if self.theme == "light" { "☾" } else { "☀" };
        div()
            .flex_none()
            .flex()
            .items_center()
            .justify_between()
            .gap(px(12.))
            .w_full()
            .px(px(20.))
            .py(px(12.))
            .bg(rgb(p.top_bar))
            .border_b_1()
            .border_color(rgb(p.border))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        div()
                            .flex_none()
                            .size(px(30.))
                            .rounded(px(7.))
                            .bg(rgb(p.selection))
                            .border_1()
                            .border_color(rgb(p.selected_border))
                            .flex()
                            .items_center()
                            .justify_center()
                            .child(
                                div()
                                    .flex()
                                    .text_size(px(17.))
                                    .font_weight(FontWeight::BOLD)
                                    .child(div().text_color(rgb(p.text)).child("F"))
                                    .child(div().text_color(rgb(p.action)).child("L")),
                            ),
                    )
                    .child(
                        div()
                            .flex()
                            .flex_col()
                            .gap(px(1.))
                            .child(
                                div()
                                    .text_size(px(15.))
                                    .font_weight(FontWeight::SEMIBOLD)
                                    .child("FLiNG Launcher"),
                            )
                            .child(muted(t("app.subtitle.linux"), p, 11.5)),
                    ),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(6.))
                    .child(
                        styled_button(
                            "language-toggle",
                            p,
                            BtnKind::Ghost,
                            true,
                            cx.listener(|this, _, _, cx| this.toggle_language(cx)),
                        )
                        .px(px(8.))
                        .py(px(4.))
                        .min_w(px(36.))
                        .min_h(px(30.))
                        .text_size(px(12.))
                        .font_weight(FontWeight::SEMIBOLD)
                        .child(badge)
                        .with_tooltip(Some(language_tip), p),
                    )
                    .child(
                        styled_button(
                            "theme-toggle",
                            p,
                            BtnKind::Icon,
                            true,
                            cx.listener(|this, _, _, cx| this.toggle_theme(cx)),
                        )
                        .text_size(px(16.))
                        .child(theme_glyph)
                        .with_tooltip(Some(theme_tip), p),
                    )
                    .child(div().w(px(1.)).h(px(20.)).bg(rgb(p.border)).mx(px(4.)))
                    .child(
                        styled_button(
                            "refresh-library",
                            p,
                            BtnKind::Normal,
                            !self.busy,
                            cx.listener(|this, _, _, cx| this.refresh_library_async(cx)),
                        )
                        .child(t("topbar.refresh_library")),
                    )
                    .child(
                        styled_button(
                            "add-game",
                            p,
                            BtnKind::Normal,
                            !self.busy,
                            cx.listener(|this, _, _, cx| this.open_add_game(cx)),
                        )
                        .child(t("topbar.add_game")),
                    ),
            )
    }

    fn render_rail(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let hidden_count = self.model.rows.iter().filter(|r| r.hidden).count();
        let show_hidden_label = if hidden_count > 0 {
            f("rail.show_hidden_count", &[("count", &hidden_count)])
        } else {
            t("rail.show_hidden")
        };
        let show_hidden = self.model.show_hidden;
        let count = self.model.rail_rows.len();
        let mut list = div()
            .id("rail-list")
            .flex_1()
            .min_h(px(0.))
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap(px(2.));
        for row in &self.model.rail_rows {
            let row_clone = row.clone();
            let hide_row = row.clone();
            let hide_row_label = row.hidden;
            let hide_tip = row.hide_tooltip();
            let key = row.key();
            let selected = self
                .model
                .selected
                .as_ref()
                .is_some_and(|sel| sel.key() == key);
            let hide_key = key.clone();
            let hide_btn = styled_button(
                format!("rail-hide-{hide_key}"),
                p,
                BtnKind::RowIcon,
                true,
                cx.listener(move |this, _, _, cx| {
                    cx.stop_propagation();
                    this.set_hidden(hide_row.clone(), !hide_row.hidden, cx);
                }),
            )
                .child(
                    div()
                        .text_size(px(13.))
                        .text_color(rgb(if hide_row_label {
                            p.attention
                        } else {
                            p.muted
                        }))
                        .child(if hide_row_label { "◉" } else { "◌" }),
                )
                .with_tooltip(Some(hide_tip), p);
            let mut kind_row = div().flex().items_center().gap(px(6.)).child(
                pill(p, PillKind::Normal)
                    .child(muted(row.kind.clone(), p, 11.)),
            );
            if row.hidden {
                kind_row = kind_row.child(
                    pill(p, PillKind::Attention)
                        .child(
                            div()
                                .text_size(px(11.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(p.attention))
                                .child(row.hidden_badge_text()),
                        ),
                );
            }
            let row_el = div()
                .id(format!("rail-row-{key}"))
                .w_full()
                .flex()
                .items_center()
                .justify_between()
                .gap(px(6.))
                .px(px(10.))
                .py(px(8.))
                .rounded(px(8.))
                .border_1()
                .border_color(rgb(if selected { p.selected_border } else { p.surface }))
                .bg(rgb(if selected { p.selection } else { p.surface }))
                .cursor_pointer()
                .hover(move |s| {
                    s.bg(rgb(if selected {
                        p.selection_hover
                    } else {
                        p.row_hover
                    }))
                })
                .on_click(cx.listener(move |this, _, _, cx| {
                    this.select_rail_row(row_clone.clone(), cx);
                }))
                .child(
                    div()
                        .flex()
                        .flex_col()
                        .flex_1()
                        .min_w(px(0.))
                        .gap(px(4.))
                        .child(
                            div()
                                .text_size(px(13.5))
                                .font_weight(FontWeight::MEDIUM)
                                .text_color(rgb(p.text))
                                .whitespace_normal()
                                .child(SharedString::from(row.name.clone())),
                        )
                        .child(kind_row),
                )
                .child(hide_btn);
            list = list.child(row_el);
        }

        div()
            .flex_none()
            .w(px(268.))
            .h_full()
            .mr(px(16.))
            .flex()
            .flex_col()
            .rounded(px(10.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .p(px(10.))
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(6.))
                    .px(px(6.))
                    .pt(px(4.))
                    .pb(px(10.))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .justify_between()
                            .child(section(t("rail.games"), p))
                            .child(pill(p, PillKind::Normal).child(muted(count.to_string(), p, 11.))),
                    )
                    .child(
                        div()
                            .id("show-hidden")
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .cursor_pointer()
                            .on_click(cx.listener(|this, _, _, cx| this.toggle_show_hidden(cx)))
                            .child(
                                div()
                                    .flex_none()
                                    .size(px(16.))
                                    .rounded(px(3.))
                                    .border_1()
                                    .border_color(rgb(if show_hidden {
                                        p.action
                                    } else {
                                        p.border_strong
                                    }))
                                    .bg(rgb(if show_hidden { p.action_fill } else { p.input }))
                                    .flex()
                                    .items_center()
                                    .justify_center()
                                    .when(show_hidden, |d| {
                                        d.child(
                                            div()
                                                .text_size(px(10.))
                                                .font_weight(FontWeight::BOLD)
                                                .text_color(rgb(p.on_action))
                                                .child("✓"),
                                        )
                                    }),
                            )
                            .child(
                                div()
                                    .text_size(px(12.))
                                    .text_color(rgb(p.muted))
                                    .child(SharedString::from(show_hidden_label)),
                            ),
                    ),
            )
            .child(list)
    }

    fn render_step_tab(
        &self,
        p: &Palette,
        cx: &mut Context<Self>,
        step: FlowStep,
        id: &'static str,
        number: &'static str,
        title: String,
        sub: String,
        ok: bool,
        attention: bool,
        current: bool,
    ) -> Stateful<Div> {
        let palette = *p;
        let dot_bg = if ok {
            p.success_surface
        } else if attention {
            p.attention_surface
        } else if current {
            p.selection
        } else {
            p.badge
        };
        let dot_border = if ok {
            p.success
        } else if attention {
            p.attention
        } else if current {
            p.action
        } else {
            p.border_strong
        };
        let dot = div()
            .flex_none()
            .size(px(18.))
            .rounded(px(9.))
            .border_1()
            .border_color(rgb(dot_border))
            .bg(rgb(dot_bg))
            .flex()
            .items_center()
            .justify_center()
            .child(if ok {
                div()
                    .text_size(px(10.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.success))
                    .child("✓")
            } else {
                div()
                    .text_size(px(10.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.muted))
                    .child(number)
            });
        div()
            .id(id)
            .flex_1()
            .min_w(px(0.))
            .flex()
            .flex_col()
            .gap(px(3.))
            .px(px(9.))
            .py(px(8.))
            .min_h(px(52.))
            .rounded(px(9.))
            .border_1()
            .border_color(rgb(if current { p.action } else { p.border }))
            .bg(rgb(if current { p.selection } else { p.surface }))
            .cursor_pointer()
            .hover(move |s| {
                s.bg(rgb(if current {
                    palette.selection_hover
                } else {
                    palette.control_hover
                }))
                .border_color(rgb(if current {
                    palette.action
                } else {
                    palette.border_strong
                }))
            })
            .on_click(cx.listener(move |this, _, _, cx| this.set_active_step(step, cx)))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(7.))
                    .child(dot)
                    .child(
                        div()
                            .text_size(px(13.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.text))
                            .overflow_hidden()
                            .whitespace_nowrap()
                            .text_ellipsis()
                            .child(SharedString::from(title)),
                    ),
            )
            .child(
                div()
                    .pl(px(25.))
                    .text_size(px(11.5))
                    .text_color(rgb(p.muted))
                    .overflow_hidden()
                    .whitespace_nowrap()
                    .text_ellipsis()
                    .child(SharedString::from(sub)),
            )
    }

    fn render_stepper(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let sel = self.selected();
        let has_trainer = self.has_trainer;
        let all_ready =
            sel.is_some() && has_trainer && self.prefix_ready && self.selected_running;
        let step1_sub = match (&sel, has_trainer) {
            (None, _) => t("step.trainer.sub.select_game"),
            (Some(_), true) => self
                .selected_release
                .as_ref()
                .map(|r| r.label.clone())
                .unwrap_or_else(|| t("step.trainer.sub.ready")),
            (Some(_), false) => {
                if self.selected_release.is_some() {
                    t("step.trainer.sub.ready_to_download")
                } else {
                    t("step.trainer.sub.find_download")
                }
            }
        };
        let step2_sub = if sel.is_none() {
            t("step.prefix.sub.check")
        } else {
            self.prefix_summary.clone()
        };
        let step3_sub = if sel.is_none() {
            t("step.game.sub.not_running")
        } else if self.selected_running {
            t("step.game.sub.running")
        } else if self.waiting_for_game {
            t("step.game.sub.waiting")
        } else {
            t("step.game.sub.not_running")
        };
        let step4_sub = if sel.is_none() {
            t("step.launch.sub.attach")
        } else if all_ready {
            t("step.launch.sub.ready")
        } else if !has_trainer {
            t("step.launch.sub.download")
        } else if self.prefix_needs_first_launch {
            t("step.launch.sub.launch_once")
        } else if !self.prefix_ready {
            t("step.launch.sub.prepare")
        } else {
            t("step.launch.sub.start_first")
        };

        let mut row = div().w_full().flex().items_center().gap(px(5.));
        row = row
            .child(self.render_step_tab(
                p,
                cx,
                FlowStep::Trainer,
                "step-trainer",
                "1",
                t("step.trainer.title"),
                step1_sub,
                has_trainer,
                false,
                self.active_step == FlowStep::Trainer,
            ))
            .child(
                div()
                    .flex_none()
                    .text_size(px(16.))
                    .text_color(rgb(p.border_strong))
                    .child("›"),
            )
            .child(self.render_step_tab(
                p,
                cx,
                FlowStep::Prefix,
                "step-prefix",
                "2",
                t("step.prefix.title"),
                step2_sub,
                self.prefix_ready,
                sel.is_some() && !self.prefix_ready,
                self.active_step == FlowStep::Prefix,
            ))
            .child(
                div()
                    .flex_none()
                    .text_size(px(16.))
                    .text_color(rgb(p.border_strong))
                    .child("›"),
            )
            .child(self.render_step_tab(
                p,
                cx,
                FlowStep::Game,
                "step-game",
                "3",
                t("step.game.title"),
                step3_sub,
                self.selected_running,
                false,
                self.active_step == FlowStep::Game || self.waiting_for_game,
            ))
            .child(
                div()
                    .flex_none()
                    .text_size(px(16.))
                    .text_color(rgb(p.border_strong))
                    .child("›"),
            )
            .child(self.render_step_tab(
                p,
                cx,
                FlowStep::Launch,
                "step-launch",
                "4",
                t("step.launch.title"),
                step4_sub,
                all_ready,
                false,
                self.active_step == FlowStep::Launch,
            ));
        row
    }

    fn render_trainer_panel(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let sel = self.selected();
        let has_trainer = self.has_trainer;
        let pointer_enabled = sel.is_some() && !self.busy;
        let placeholder = match &sel {
            None => t("trainer.search.placeholder_empty"),
            Some(game) => f("trainer.search.placeholder_game", &[("game", &game.name)]),
        };
        let release_count = self.model.releases.len();
        let downloaded_count = self.model.downloaded.len();
        let search_primary = sel.is_some() && !has_trainer && self.selected_release.is_none();
        let focused = self.active_input == Some(InputField::Search);
        let search_box = text_input(
            "search-input",
            &self.model.search_text,
            &placeholder,
            focused,
            p,
            pointer_enabled,
            cx.listener(|this, _, window, cx| {
                this.active_input = Some(InputField::Search);
                window.focus(&this.focus_handle, cx);
                cx.notify();
            }),
        )
        .flex_1()
        .min_w(px(0.));

        let mut content = div()
            .flex()
            .flex_col()
            .gap(px(12.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(section(t("trainer.heading"), p))
                            .when(release_count > 0, |d| {
                                d.child(
                                    pill(p, PillKind::Normal)
                                        .child(muted(release_count.to_string(), p, 11.)),
                                )
                            }),
                    )
                    .child(
                        styled_button(
                            "refresh-catalog",
                            p,
                            BtnKind::Ghost,
                            sel.is_some() && !self.busy,
                            cx.listener(|this, _, _, cx| this.search_fling_async(true, cx)),
                        )
                        .px(px(8.))
                        .py(px(4.))
                        .min_h(px(26.))
                        .text_size(px(12.))
                        .child(
                            div()
                                .flex()
                                .items_center()
                                .gap(px(6.))
                                .child(div().text_size(px(13.)).child("⟳"))
                                .child(t("trainer.refresh_catalog")),
                        )
                        .with_tooltip(Some(t("trainer.refresh_catalog.tooltip")), p),
                    ),
            )
            .child(
                div()
                    .flex()
                    .flex_col()
                    .gap(px(8.))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(8.))
                            .child(
                                div()
                                    .flex_none()
                                    .text_size(px(14.))
                                    .text_color(rgb(p.muted))
                                    .child("⌕"),
                            )
                            .child(search_box)
                            .child(
                                styled_button(
                                    "search-button",
                                    p,
                                    if search_primary {
                                        BtnKind::Primary
                                    } else {
                                        BtnKind::Normal
                                    },
                                    pointer_enabled,
                                    cx.listener(|this, _, _, cx| this.search_fling_async(false, cx)),
                                )
                                .flex_none()
                                .child(t("trainer.search.button")),
                            ),
                    )
                    .when(
                        self.catalog_match_row_visible && !self.model.catalog_matches.is_empty(),
                        |d| {
                            let current_title = self
                                .model
                                .catalog_matches
                                .get(self.selected_catalog_match)
                                .map(|m| m.title.clone())
                                .unwrap_or_default();
                            let mut block = div()
                                .flex()
                                .flex_col()
                                .gap(px(4.))
                                .child(
                                    div()
                                        .flex()
                                        .items_center()
                                        .gap(px(10.))
                                        .child(muted(t("trainer.matched_page"), p, 12.))
                                        .child(
                                            combo_display(
                                                "catalog-match-picker",
                                                current_title,
                                                p,
                                                cx.listener(|this, _, _, cx| {
                                                    this.match_picker_open = !this.match_picker_open;
                                                    cx.notify();
                                                }),
                                            )
                                            .flex_1()
                                            .min_w(px(0.)),
                                        ),
                                );
                            if self.match_picker_open {
                                let matches = self.model.catalog_matches.clone();
                                let selected_index = self.selected_catalog_match;
                                let mut list = div()
                                    .id("catalog-match-options")
                                    .flex()
                                    .flex_col()
                                    .gap(px(2.))
                                    .max_h(px(160.))
                                    .overflow_y_scroll()
                                    .p(px(4.))
                                    .rounded(px(7.))
                                    .border_1()
                                    .border_color(rgb(p.border))
                                    .bg(rgb(p.input));
                                for (idx, entry) in matches.iter().enumerate() {
                                    list = list.child(dropdown_row(
                                        format!("catalog-match-{idx}"),
                                        entry.title.clone(),
                                        idx == selected_index,
                                        p,
                                        cx.listener(move |this, _, _, cx| {
                                            this.select_catalog_match(idx, cx);
                                        }),
                                    ));
                                }
                                block = block.child(list);
                            }
                            d.child(block)
                        },
                    ),
            )
            .child(if self.model.releases.is_empty() {
                muted(t("trainer.releases.empty"), p, 12.5).into_any()
            } else {
                let mut list = div()
                    .id("release-list")
                    .w_full()
                    .flex()
                    .flex_col()
                    .gap(px(2.))
                    .max_h(px(200.))
                    .overflow_y_scroll();
                for (idx, release) in self.model.releases.iter().enumerate() {
                    let release_clone = release.clone();
                    let selected = self
                        .selected_release
                        .as_ref()
                        .is_some_and(|r| r.download_url == release.download_url);
                    let label = release.label.clone();
                    let palette = *p;
                    list = list.child(
                        div()
                            .id(format!("release-{idx}"))
                            .w_full()
                            .px(px(10.))
                            .py(px(8.))
                            .rounded(px(8.))
                            .border_1()
                            .border_color(rgb(if selected { p.selected_border } else { p.surface }))
                            .bg(rgb(if selected { p.selection } else { p.surface }))
                            .cursor_pointer()
                            .hover(move |s| {
                                s.bg(rgb(if selected {
                                    palette.selection_hover
                                } else {
                                    palette.row_hover
                                }))
                            })
                            .on_click(cx.listener(move |this, _, _, cx| {
                                this.select_release(release_clone.clone(), cx);
                            }))
                            .child(
                                div()
                                    .text_size(px(13.5))
                                    .text_color(rgb(p.text))
                                    .whitespace_normal()
                                    .child(SharedString::from(label)),
                            ),
                    );
                }
                list.into_any()
            });

        if let Some(release) = &self.selected_release {
            if sel.is_some() && !has_trainer {
                let release_label = release.label.clone();
                content = content.child(
                    div()
                        .w_full()
                        .flex()
                        .items_center()
                        .justify_between()
                        .gap(px(12.))
                        .px(px(12.))
                        .py(px(10.))
                        .rounded(px(8.))
                        .border_1()
                        .border_color(rgb(p.border_strong))
                        .bg(rgb(p.card))
                        .child(
                            div()
                                .flex_1()
                                .min_w(px(0.))
                                .flex()
                                .flex_col()
                                .gap(px(2.))
                                .child(muted(t("trainer.selected_release"), p, 11.5))
                                .child(
                                    div()
                                        .text_size(px(13.5))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(p.text))
                                        .whitespace_normal()
                                        .child(SharedString::from(release_label)),
                                ),
                        )
                        .child(
                            styled_button(
                                "download-step",
                                p,
                                BtnKind::Primary,
                                !self.busy && self.selected_release.is_some(),
                                cx.listener(|this, _, _, cx| this.download_selected_async(cx)),
                            )
                            .flex_none()
                            .child(t("trainer.download_button")),
                        ),
                );
            }
        }

        content = content
            .child(divider(p))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(section(t("trainer.downloaded.heading"), p))
                    .when(downloaded_count > 0, |d| {
                        let game_for_delete = sel.clone();
                        d.child(
                            styled_button(
                                "delete-all-downloaded",
                                p,
                                BtnKind::DangerGhost,
                                !self.busy && downloaded_count > 0,
                                cx.listener(move |this, _, _, cx| {
                                    if let Some(game) = game_for_delete.clone() {
                                        this.request_delete_all_downloaded(game, cx);
                                    }
                                }),
                            )
                            .px(px(8.))
                            .py(px(4.))
                            .min_h(px(26.))
                            .text_size(px(12.))
                            .child(t("trainer.downloaded.delete_all")),
                        )
                    }),
            );

        if self.model.downloaded.is_empty() {
            content = content.child(muted(t("trainer.downloaded.empty"), p, 12.5));
        } else {
            let mut list = div()
                .id("downloaded-list")
                .w_full()
                .flex()
                .flex_col()
                .gap(px(2.))
                .max_h(px(180.))
                .overflow_y_scroll();
            for (idx, download) in self.model.downloaded.iter().enumerate() {
                let download_clone = download.clone();
                let delete_download = download.clone();
                let game_for_delete = sel.clone();
                let selected = self
                    .downloaded_trainer_dir
                    .as_ref()
                    .is_some_and(|dir| *dir == download.dir);
                let label = download.record.label.clone();
                let palette = *p;
                let row = div()
                    .id(format!("downloaded-{idx}"))
                    .w_full()
                    .flex()
                    .items_center()
                    .justify_between()
                    .gap(px(8.))
                    .px(px(10.))
                    .py(px(8.))
                    .rounded(px(8.))
                    .border_1()
                    .border_color(rgb(if selected { p.selected_border } else { p.surface }))
                    .bg(rgb(if selected { p.selection } else { p.surface }))
                    .cursor_pointer()
                    .hover(move |s| {
                        s.bg(rgb(if selected {
                            palette.selection_hover
                        } else {
                            palette.row_hover
                        }))
                    })
                    .on_click(cx.listener(move |this, _, _, cx| {
                        this.select_downloaded(download_clone.clone(), cx);
                    }))
                    .child(
                        div()
                            .flex_1()
                            .min_w(px(0.))
                            .text_size(px(13.5))
                            .text_color(rgb(p.text))
                            .whitespace_normal()
                            .child(SharedString::from(label)),
                    )
                        .child(
                            styled_button(
                                format!("download-delete-{idx}"),
                                p,
                                BtnKind::DangerRowIcon,
                                true,
                                cx.listener(move |this, _, _, cx| {
                                    cx.stop_propagation();
                                    if let Some(game) = game_for_delete.clone() {
                                        this.request_delete_downloaded(
                                            game,
                                            delete_download.clone(),
                                            cx,
                                        );
                                    }
                                }),
                            )
                            .child(div().text_size(px(11.)).child("✕"))
                            .with_tooltip(Some(t("trainer.downloaded.delete_tooltip")), p),
                        );
                list = list.child(row);
            }
            content = content.child(list);
        }

        panel(p, p.surface).child(content)
    }

    fn render_prefix_panel(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let sel = self.selected();
        let prepare_primary = sel.is_some()
            && !self.prefix_ready
            && self.prefix_can_prepare
            && !self.selected_running;
        let prepare_enabled =
            sel.is_some() && !self.busy && !self.selected_running && !self.prefix_ready;
        let prepare_label = if self.preparing_prefix {
            t("prefix.preparing_button")
        } else {
            t("prefix.prepare_button")
        };
        let prepare_tip = if self.selected_running {
            Some(t("prefix.tooltip.close_game"))
        } else if self.prefix_ready {
            Some(t("prefix.tooltip.already_ready"))
        } else {
            None
        };
        let mut content = div()
            .flex()
            .flex_col()
            .gap(px(14.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(section(t("prefix.heading"), p))
                    .when(self.readiness_badge.is_some(), |d| {
                        let badge = self.readiness_badge.as_ref().unwrap();
                        let kind = match badge.state {
                            BadgeState::Ok => PillKind::Ok,
                            BadgeState::Attention => PillKind::Attention,
                            BadgeState::Muted => PillKind::Normal,
                        };
                        let color = match badge.state {
                            BadgeState::Ok => p.success,
                            BadgeState::Attention => p.attention,
                            BadgeState::Muted => p.muted,
                        };
                        d.child(pill(p, kind).child(
                            div()
                                .text_size(px(12.))
                                .font_weight(FontWeight::SEMIBOLD)
                                .text_color(rgb(color))
                                .child(SharedString::from(badge.label.clone())),
                        ))
                    }),
            );

        let indicator = |text: &str, state: IndicatorState| -> Div {
            let (kind, color) = match state {
                IndicatorState::Ok => (PillKind::Ok, p.success),
                IndicatorState::Attention => (PillKind::Attention, p.attention),
                IndicatorState::Muted => (PillKind::Normal, p.muted),
            };
            pill(p, kind).child(
                div()
                    .text_size(px(12.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(color))
                    .child(SharedString::from(text.to_string())),
            )
        };

        let mut rows = div().flex().flex_col().gap(px(10.));
        rows = rows
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        div()
                            .w(px(112.))
                            .flex_none()
                            .text_size(px(12.))
                            .text_color(rgb(p.muted))
                            .child(t("prefix.label.prefix")),
                    )
                    .child(mono(self.prefix_path.clone(), p)),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        div()
                            .w(px(112.))
                            .flex_none()
                            .text_size(px(12.))
                            .text_color(rgb(p.muted))
                            .child(t("prefix.label.proton")),
                    )
                    .child(mono(self.proton_path.clone(), p)),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        div()
                            .w(px(112.))
                            .flex_none()
                            .text_size(px(12.))
                            .text_color(rgb(p.muted))
                            .child(".NET 4.8"),
                    )
                    .child(indicator(&self.dotnet_indicator, self.dotnet_state)),
            )
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(10.))
                    .child(
                        div()
                            .w(px(112.))
                            .flex_none()
                            .text_size(px(12.))
                            .text_color(rgb(p.muted))
                            .child("VC++ 2022"),
                    )
                    .child(indicator(&self.vc_indicator, self.vc_state)),
            );
        content = content.child(rows);
        if !self.prefix_diag.is_empty() {
            content = content.child(muted(self.prefix_diag.clone(), p, 12.5));
        }
        content = content
            .child(divider(p))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        styled_button(
                            "prepare-prefix",
                            p,
                            if prepare_primary {
                                BtnKind::Primary
                            } else {
                                BtnKind::Normal
                            },
                            prepare_enabled,
                            cx.listener(|this, _, _, cx| this.prepare_prefix_async(cx)),
                        )
                        .child(prepare_label)
                        .with_tooltip(prepare_tip, p),
                    )
                    .when(sel.is_some() && self.prefix_ready, |d| {
                        d.child(
                            styled_button(
                                "prefix-next-step",
                                p,
                                BtnKind::Ghost,
                                true,
                                cx.listener(|this, _, _, cx| {
                                    this.set_active_step(FlowStep::Game, cx)
                                }),
                            )
                            .child(t("prefix.continue_to_game")),
                        )
                    }),
            );
        panel(p, p.surface).child(content)
    }

    fn render_game_panel(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let sel = self.selected();
        let has_trainer = self.has_trainer;
        let all_ready = sel.is_some() && has_trainer && self.prefix_ready && self.selected_running;
        let description = match &sel {
            None => t("game.desc.select"),
            Some(game) => {
                if self.selected_running {
                    f("game.desc.running", &[("game", &game.name)])
                } else if self.waiting_for_game {
                    f("game.desc.waiting", &[("game", &game.name)])
                } else if self.prefix_needs_first_launch {
                    f("game.desc.first_launch", &[("game", &game.name)])
                } else {
                    f("game.desc.start", &[("game", &game.name)])
                }
            }
        };
        let start_content = if self.selected_running {
            t("game.start.running")
        } else {
            match sel.as_ref().map(|g| &g.id) {
                Some(GameId::Steam { .. }) => t("game.start.steam"),
                Some(GameId::Faugus { .. }) => t("game.start.faugus"),
                Some(GameId::Local { .. }) | None => t("game.start.local"),
            }
        };
        let start_primary = sel.is_some()
            && !self.selected_running
            && ((has_trainer && self.prefix_ready) || self.prefix_needs_first_launch);
        let start_enabled = sel.is_some() && !self.busy && !self.selected_running;
        let game_for_start = sel.clone();

        let content = div()
            .flex()
            .flex_col()
            .gap(px(14.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_between()
                    .child(section(t("game.heading"), p))
                    .when(self.selected_running, |d| {
                        d.child(
                            pill(p, PillKind::Ok)
                                .gap(px(5.))
                                .child(
                                    div()
                                        .size(px(6.))
                                        .rounded(px(3.))
                                        .bg(rgb(p.success)),
                                )
                                .child(
                                    div()
                                        .text_size(px(12.))
                                        .font_weight(FontWeight::SEMIBOLD)
                                        .text_color(rgb(p.success))
                                        .child(t("game.running_badge")),
                                ),
                        )
                    }),
            )
            .child(muted(description, p, 13.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        styled_button(
                            "start-game",
                            p,
                            if start_primary {
                                BtnKind::Primary
                            } else {
                                BtnKind::Normal
                            },
                            start_enabled,
                            cx.listener(move |this, _, _, cx| {
                                if let Some(row) = game_for_start.clone() {
                                    this.start_game(row, cx);
                                }
                            }),
                        )
                        .child(start_content),
                    )
                    .when(self.waiting_for_game, |d| {
                        d.child(
                            styled_button(
                                "cancel-wait",
                                p,
                                BtnKind::Ghost,
                                true,
                                cx.listener(|this, _, _, cx| this.cancel_game_wait(cx)),
                            )
                            .child(t("game.cancel_wait")),
                        )
                    })
                    .when(
                        sel.is_some() && self.selected_running && has_trainer && self.prefix_ready,
                        |d| {
                            d.child(
                                styled_button(
                                    "game-next-step",
                                    p,
                                    BtnKind::Ghost,
                                    true,
                                    cx.listener(|this, _, _, cx| {
                                        this.set_active_step(FlowStep::Launch, cx)
                                    }),
                                )
                                .child(t("game.continue_to_launch")),
                            )
                        },
                    ),
            );
        let _ = all_ready;
        panel(p, p.surface).child(content)
    }

    fn render_launch_panel(&self, p: &Palette, cx: &mut Context<Self>) -> Div {
        let sel = self.selected();
        let has_trainer = self.has_trainer;
        let all_ready =
            sel.is_some() && has_trainer && self.prefix_ready && self.selected_running;
        let signature = match (&sel, &self.selected_release) {
            (None, _) => t("launch.signature.empty"),
            (Some(game), Some(release)) => format!("{} — {}", game.name, release.label),
            (Some(game), None) => f("launch.signature.none", &[("game", &game.name)]),
        };
        let trainer_check = if has_trainer {
            let label = self
                .selected_release
                .as_ref()
                .map(|r| r.label.clone())
                .unwrap_or_default();
            f("launch.check.trainer_ready", &[("label", &label)])
        } else if let Some(release) = &self.selected_release {
            f("launch.check.trainer_not_downloaded", &[("label", &release.label)])
        } else {
            t("launch.check.trainer_none")
        };
        let prefix_check = if self.prefix_ready {
            t("launch.check.prefix_ready")
        } else {
            f("launch.check.prefix_not_ready", &[("summary", &self.prefix_summary)])
        };
        let game_name = sel
            .as_ref()
            .map(|g| g.name.clone())
            .unwrap_or_else(|| t("step.game.title"));
        let game_check = if self.selected_running {
            f("launch.check.game_running", &[("game", &game_name)])
        } else if self.waiting_for_game {
            f("launch.check.game_waiting", &[("game", &game_name)])
        } else {
            t("launch.check.game_not_running")
        };
        let trainer_color = if has_trainer { p.success } else { p.muted };
        let prefix_color = if self.prefix_ready {
            p.success
        } else if sel.is_some() {
            p.attention
        } else {
            p.muted
        };
        let game_color = if self.selected_running {
            p.success
        } else {
            p.muted
        };

        let check_row = |text: String, color: u32, fix_visible: bool, fix_label: String, step: FlowStep| {
            let mut row = div()
                .w_full()
                .flex()
                .items_center()
                .justify_between()
                .gap(px(8.))
                .child(
                    div()
                        .flex_1()
                        .min_w(px(0.))
                        .text_size(px(13.))
                        .text_color(rgb(color))
                        .whitespace_normal()
                        .child(SharedString::from(text)),
                );
            if fix_visible {
                row = row.child(
                    styled_button(
                        format!("launch-fix-{:?}", step),
                        p,
                        BtnKind::Ghost,
                        true,
                        cx.listener(move |this, _, _, cx| this.set_active_step(step, cx)),
                    )
                    .px(px(8.))
                    .py(px(3.))
                    .min_h(px(24.))
                    .text_size(px(12.))
                    .child(fix_label),
                );
            }
            row
        };

        let checklist = div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(8.))
            .px(px(12.))
            .py(px(10.))
            .rounded(px(8.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .child(check_row(
                trainer_check,
                trainer_color,
                sel.is_some() && !has_trainer,
                t("launch.fix.trainer"),
                FlowStep::Trainer,
            ))
            .child(check_row(
                prefix_check,
                prefix_color,
                sel.is_some() && !self.prefix_ready,
                t("launch.fix.prefix"),
                FlowStep::Prefix,
            ))
            .child(check_row(
                game_check,
                game_color,
                sel.is_some() && !self.selected_running,
                t("launch.fix.game"),
                FlowStep::Game,
            ));

        let primary_visible = sel.is_some() && self.selected_release.is_some();
        let primary_content = match self.primary_action_kind {
            PrimaryActionKind::Search => t("launch.action.search"),
            PrimaryActionKind::Download => t("launch.action.download"),
            PrimaryActionKind::RunTrainer => t("launch.action.run"),
        };
        let primary_primary = all_ready
            || (sel.is_some() && self.selected_release.is_some() && !has_trainer);

        let mut content = div()
            .flex()
            .flex_col()
            .gap(px(14.))
            .child(section(t("launch.heading"), p))
            .child(
                div()
                    .text_size(px(14.5))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.text))
                    .whitespace_normal()
                    .child(SharedString::from(signature)),
            )
            .child(checklist);
        if primary_visible {
            content = content.child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        styled_button(
                            "primary-action",
                            p,
                            if primary_primary {
                                BtnKind::Primary
                            } else {
                                BtnKind::Normal
                            },
                            !self.busy && sel.is_some(),
                            cx.listener(|this, _, _, cx| this.primary_action_clicked(cx)),
                        )
                        .child(primary_content),
                    ),
            );
        }
        panel(p, p.card).child(content)
    }

    fn render_detail(&self, p: &Palette, cx: &mut Context<Self>) -> Stateful<Div> {
        let sel = self.selected();
        let mut col = div().flex().flex_col().gap(px(14.));

        let mut warnings: Vec<String> = Vec::new();
        warnings.extend(self.steam_scan.warnings.iter().cloned());
        if let Some(faugus) = &self.faugus_scan {
            warnings.extend(faugus.warnings.iter().cloned());
        }
        if !warnings.is_empty() && !self.warnings_dismissed {
            let extra = warnings.len().saturating_sub(6);
            let mut lines: Vec<String> = warnings.iter().take(6).cloned().collect();
            if extra > 0 {
                lines.push(f("warnings.more", &[("count", &extra)]));
            }
            let mut banner_text = div()
                .flex()
                .flex_col()
                .gap(px(2.))
                .child(
                    div()
                        .text_size(px(12.5))
                        .font_weight(FontWeight::SEMIBOLD)
                        .text_color(rgb(p.attention))
                        .child(t("warnings.title")),
                );
            for line in &lines {
                banner_text = banner_text.child(
                    div()
                        .text_size(px(12.))
                        .text_color(rgb(p.attention))
                        .whitespace_normal()
                        .child(SharedString::from(line.clone())),
                );
            }
            col = col.child(
                div()
                    .w_full()
                    .flex()
                    .items_start()
                    .justify_between()
                    .gap(px(10.))
                    .px(px(14.))
                    .py(px(10.))
                    .rounded(px(10.))
                    .border_1()
                    .border_color(rgb(p.attention_border))
                    .bg(rgb(p.attention_surface))
                    .child(banner_text)
                    .child(
                        styled_button(
                            "dismiss-warnings",
                            p,
                            BtnKind::Ghost,
                            true,
                            cx.listener(|this, _, _, cx| {
                                this.warnings_dismissed = true;
                                cx.notify();
                            }),
                        )
                        .px(px(8.))
                        .py(px(4.))
                        .min_h(px(26.))
                        .text_size(px(12.))
                        .child(t("warnings.dismiss")),
                    ),
            );
        }

        let heading = sel
            .as_ref()
            .map(|g| g.name.clone())
            .unwrap_or_else(|| t("header.library"));
        let subtitle = match &sel {
            None => t("header.empty_subtitle"),
            Some(row) => {
                if row.hidden {
                    f("header.entry_subtitle_hidden", &[("kind", &row.kind)])
                } else {
                    f("header.entry_subtitle", &[("kind", &row.kind)])
                }
            }
        };
        let kind_badge = sel.as_ref().map(|row| {
            pill(p, PillKind::Normal).child(
                div()
                    .text_size(px(11.5))
                    .font_weight(FontWeight::MEDIUM)
                    .text_color(rgb(p.muted))
                    .child(SharedString::from(row.kind.clone())),
            )
        });

        let header_left = div()
            .flex()
            .flex_col()
            .gap(px(4.))
            .flex_1()
            .min_w(px(0.))
            .child(
                div()
                    .flex()
                    .items_center()
                    .gap(px(8.))
                    .child(
                        div()
                            .text_size(px(24.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .line_height(px(30.))
                            .text_color(rgb(p.text))
                            .child(SharedString::from(heading)),
                    )
                    .when(kind_badge.is_some(), |d| d.child(kind_badge.unwrap())),
            )
            .child(muted(subtitle, p, 13.));
        col = col.child(
            div()
                .flex()
                .items_start()
                .justify_between()
                .gap(px(10.))
                .child(header_left)
                .child(
                    styled_button(
                        "open-fling-page",
                        p,
                        BtnKind::Ghost,
                        sel.is_some(),
                        cx.listener(|this, _, _, cx| this.open_fling_page(cx)),
                    )
                    .flex_none()
                    .text_size(px(12.))
                    .child(
                        div()
                            .flex()
                            .items_center()
                            .gap(px(6.))
                            .child(t("header.fling_page"))
                            .child("↗"),
                    )
                    .with_tooltip(Some(t("header.fling_page.tooltip")), p),
                ),
        );

        col = col.child(self.render_stepper(p, cx));

        if self.progress_visible() {
            col = col.child(
                div()
                    .w_full()
                    .h(px(3.))
                    .rounded(px(2.))
                    .bg(rgb(p.track))
                    .overflow_hidden()
                    .child(
                        div()
                            .w(px(180.))
                            .h_full()
                            .bg(rgb(p.action))
                            .rounded(px(2.)),
                    ),
            );
        }

        col = col.child(match self.active_step {
            FlowStep::Trainer => self.render_trainer_panel(p, cx),
            FlowStep::Prefix => self.render_prefix_panel(p, cx),
            FlowStep::Game => self.render_game_panel(p, cx),
            FlowStep::Launch => self.render_launch_panel(p, cx),
        });

        div()
            .id("detail-scroll")
            .flex_1()
            .h_full()
            .min_w(px(0.))
            .min_h(px(0.))
            .overflow_y_scroll()
            .pr(px(12.))
            .child(col)
    }

    fn render_status_bar(&self, p: &Palette) -> Div {
        div()
            .flex_none()
            .flex()
            .items_center()
            .w_full()
            .px(px(20.))
            .py(px(9.))
            .bg(rgb(p.top_bar))
            .border_t_1()
            .border_color(rgb(p.border))
            .child(
                div()
                    .flex_none()
                    .size(px(7.))
                    .rounded(px(4.))
                    .mr(px(9.))
                    .bg(rgb(if self.status_attention {
                        p.attention
                    } else {
                        p.muted
                    })),
            )
            .child(
                div()
                    .flex_1()
                    .min_w(px(0.))
                    .text_size(px(12.))
                    .text_color(rgb(p.muted))
                    .whitespace_normal()
                    .child(SharedString::from(self.status_line.clone())),
            )
            .child(
                div()
                    .flex_none()
                    .ml(px(14.))
                    .text_size(px(11.5))
                    .text_color(rgb(p.subtle))
                    .child(t("footer.shortcuts")),
            )
    }

    fn render_confirm_overlay(&self, p: &Palette, cx: &mut Context<Self>) -> Stateful<Div> {
        let Some(dialog) = &self.confirm else {
            return div().id("confirm-overlay-empty").hidden();
        };
        let mut body = div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(2.))
            .px(px(20.))
            .py(px(16.));
        for line in dialog.body.split('\n') {
            if line.is_empty() {
                body = body.child(div().w_full().h(px(8.)));
            } else {
                body = body.child(
                    div()
                        .w_full()
                        .text_size(px(13.))
                        .line_height(px(20.))
                        .text_color(rgb(p.text))
                        .whitespace_normal()
                        .child(SharedString::from(line.to_string())),
                );
            }
        }
        let card = div()
            .w(px(560.))
            .min_w(px(420.))
            .flex()
            .flex_col()
            .rounded(px(10.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .shadow_xl()
            .overflow_hidden()
            .child(
                div()
                    .px(px(20.))
                    .py(px(14.))
                    .bg(rgb(p.top_bar))
                    .border_b_1()
                    .border_color(rgb(p.border))
                    .child(
                        div()
                            .text_size(px(16.))
                            .font_weight(FontWeight::SEMIBOLD)
                            .text_color(rgb(p.text))
                            .child(SharedString::from(dialog.title.clone())),
                    ),
            )
            .child(body)
            .child(
                div()
                    .flex()
                    .items_center()
                    .justify_end()
                    .gap(px(8.))
                    .px(px(20.))
                    .py(px(12.))
                    .bg(rgb(p.top_bar))
                    .border_t_1()
                    .border_color(rgb(p.border))
                    .child(
                        styled_button(
                            "confirm-cancel",
                            p,
                            BtnKind::Normal,
                            true,
                            cx.listener(|this, _, _, cx| this.resolve_confirm(false, cx)),
                        )
                        .child(t("confirm.cancel")),
                    )
                    .child(
                        styled_button(
                            "confirm-accept",
                            p,
                            BtnKind::Primary,
                            true,
                            cx.listener(|this, _, _, cx| this.resolve_confirm(true, cx)),
                        )
                        .child(SharedString::from(dialog.confirm_label.clone())),
                    ),
            );
        div()
            .id("confirm-overlay")
            .absolute()
            .top(px(0.))
            .left(px(0.))
            .size_full()
            .occlude()
            .bg(rgba(0x00000099))
            .flex()
            .items_center()
            .justify_center()
            .child(card)
    }

    fn render_add_game_overlay(&self, p: &Palette, cx: &mut Context<Self>) -> Stateful<Div> {
        let Some(dialog) = &self.add_game else {
            return div().id("add-game-overlay-empty").hidden();
        };
        let input_with_browse = |id: &'static str,
                                 value: &str,
                                 placeholder: &str,
                                 field: InputField,
                                 browse: fn(&mut Workbench, &mut Context<Workbench>),
                                 cx: &mut Context<Workbench>| {
            let focused = self.active_input == Some(field);
            let placeholder_owned = placeholder.to_string();
            let input = text_input(
                id,
                value,
                &placeholder_owned,
                focused,
                p,
                true,
                cx.listener(move |this, _: &MouseDownEvent, window, cx| {
                    this.active_input = Some(field);
                    window.focus(&this.focus_handle, cx);
                    cx.notify();
                }),
            )
            .flex_1()
            .min_w(px(0.));
            div()
                .w_full()
                .flex()
                .items_center()
                .gap(px(8.))
                .child(input)
                .child(
                    styled_button(
                        format!("{id}-browse"),
                        p,
                        BtnKind::Normal,
                        true,
                        cx.listener(move |this, _, _, cx| browse(this, cx)),
                    )
                    .flex_none()
                    .child(t("add_game.browse")),
                )
        };

        let mut body = div()
            .id("add-game-body")
            .flex_1()
            .min_h(px(0.))
            .overflow_y_scroll()
            .flex()
            .flex_col()
            .gap(px(12.))
            .px(px(20.))
            .py(px(14.));

        // ---- Card 1: Game ----
        let mut game_card = div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(10.))
            .p(px(15.))
            .rounded(px(10.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .child(section(t("add_game.section.game"), p))
            .child(field(
                t("add_game.field.exe"),
                p,
                input_with_browse(
                    "add-exe",
                    &dialog.exe,
                    &t("add_game.field.exe_placeholder"),
                    InputField::AddExe,
                    Workbench::add_browse_exe,
                    cx,
                ),
            ))
            .child(field(
                t("add_game.field.name"),
                p,
                text_input(
                    "add-name",
                    &dialog.name,
                    &t("add_game.field.name_placeholder"),
                    self.active_input == Some(InputField::AddName),
                    p,
                    true,
                    cx.listener(|this, _: &MouseDownEvent, window, cx| {
                        this.active_input = Some(InputField::AddName);
                        window.focus(&this.focus_handle, cx);
                        cx.notify();
                    }),
                )
                .w_full(),
            ))
            .child(
                styled_button(
                    "add-advanced-toggle",
                    p,
                    BtnKind::Ghost,
                    true,
                    cx.listener(|this, _, _, cx| {
                        if let Some(dialog) = this.add_game.as_mut() {
                            dialog.show_advanced = !dialog.show_advanced;
                        }
                        cx.notify();
                    }),
                )
                .px(px(4.))
                .py(px(4.))
                .min_h(px(26.))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(6.))
                        .child(div().text_size(px(12.)).text_color(rgb(p.muted)).child(if dialog.show_advanced {
                            "▾"
                        } else {
                            "▸"
                        }))
                        .child(
                            div()
                                .text_size(px(12.))
                                .text_color(rgb(p.muted))
                                .child(t("add_game.advanced.toggle")),
                        ),
                ),
            );
        if dialog.show_advanced {
            game_card = game_card
                .child(muted(t("add_game.advanced.hint"), p, 11.5))
                .child(input_with_browse(
                    "add-running-exe",
                    &dialog.running_exe,
                    &t("add_game.advanced.placeholder"),
                    InputField::AddRunningExe,
                    Workbench::add_browse_running_exe,
                    cx,
                ));
        }
        body = body.child(game_card);

        // ---- Card 2: Runtime prefix ----
        let mut prefix_card = div()
            .w_full()
            .flex()
            .flex_col()
            .gap(px(12.))
            .p(px(15.))
            .rounded(px(10.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .child(section(t("add_game.section.prefix"), p));

        let mut profile_control = div()
            .flex()
            .flex_col()
            .gap(px(4.))
            .child(
                combo_display(
                    "add-profile-picker",
                    dialog.profile_display(),
                    p,
                    cx.listener(|this, _, _, cx| {
                        if let Some(dialog) = this.add_game.as_mut() {
                            dialog.profile_open = !dialog.profile_open;
                            dialog.proton_open = false;
                        }
                        cx.notify();
                    }),
                ),
            );
        if dialog.profile_open {
            let profiles = dialog.store.profiles.clone();
            let selected_idx = dialog.profile_index;
            let mut options = div()
                .id("add-profile-options")
                .w_full()
                .flex()
                .flex_col()
                .gap(px(2.))
                .max_h(px(160.))
                .overflow_y_scroll()
                .p(px(4.))
                .rounded(px(7.))
                .border_1()
                .border_color(rgb(p.border))
                .bg(rgb(p.input));
            options = options.child(dropdown_row(
                "add-profile-opt-new",
                t("add_game.profile.new"),
                selected_idx == 0,
                p,
                cx.listener(|this, _, _, cx| {
                    if let Some(dialog) = this.add_game.as_mut() {
                        dialog.profile_index = 0;
                        dialog.profile_open = false;
                    }
                    cx.notify();
                }),
            ));
            for (idx, profile) in profiles.iter().enumerate() {
                let label = format!("{} — {}", profile.label, profile.prefix_root);
                let option_index = idx + 1;
                options = options.child(dropdown_row(
                    format!("add-profile-opt-{idx}"),
                    label,
                    selected_idx == option_index,
                    p,
                    cx.listener(move |this, _, _, cx| {
                        if let Some(dialog) = this.add_game.as_mut() {
                            dialog.profile_index = option_index;
                            dialog.profile_open = false;
                        }
                        cx.notify();
                    }),
                ));
            }
            profile_control = profile_control.child(options);
        }
        prefix_card = prefix_card.child(field(
            t("add_game.field.profile"),
            p,
            profile_control,
        ));

        if dialog.profile_index == 0 {
            let creating = dialog.profile_index == 0;
            let mut new_panel = div()
                .w_full()
                .flex()
                .flex_col()
                .gap(px(10.))
                .child(field(
                    t("add_game.field.profile_label"),
                    p,
                    text_input(
                        "add-profile-label",
                        &dialog.profile_label,
                        &t("add_game.field.profile_label_placeholder"),
                        self.active_input == Some(InputField::AddProfileLabel),
                        p,
                        true,
                        cx.listener(|this, _: &MouseDownEvent, window, cx| {
                            this.active_input = Some(InputField::AddProfileLabel);
                            window.focus(&this.focus_handle, cx);
                            cx.notify();
                        }),
                    )
                    .w_full(),
                ))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(18.))
                        .child(radio_row(
                            "add-owned-radio",
                            t("add_game.mode.owned"),
                            dialog.owned_mode,
                            p,
                            cx.listener(|this, _, _, cx| {
                                if let Some(dialog) = this.add_game.as_mut() {
                                    dialog.owned_mode = true;
                                }
                                cx.notify();
                            }),
                        ))
                        .child(radio_row(
                            "add-existing-radio",
                            t("add_game.mode.existing"),
                            !dialog.owned_mode,
                            p,
                            cx.listener(|this, _, _, cx| {
                                if let Some(dialog) = this.add_game.as_mut() {
                                    dialog.owned_mode = false;
                                }
                                cx.notify();
                            }),
                        )),
                );
            if creating && dialog.owned_mode {
                new_panel = new_panel.child(
                    div()
                        .w_full()
                        .px(px(10.))
                        .py(px(8.))
                        .rounded(px(7.))
                        .border_1()
                        .border_color(rgb(p.border))
                        .bg(rgb(p.card))
                        .child(
                            div()
                                .text_size(px(11.5))
                                .text_color(rgb(p.muted))
                                .whitespace_normal()
                                .child(t("add_game.owned_hint")),
                        ),
                );
            }
            if creating && !dialog.owned_mode {
                new_panel = new_panel
                    .child(field(
                        t("add_game.field.existing_prefix"),
                        p,
                        input_with_browse(
                            "add-prefix-root",
                            &dialog.prefix_root,
                            &t("add_game.field.existing_prefix_placeholder"),
                            InputField::AddPrefixRoot,
                            Workbench::add_browse_prefix,
                            cx,
                        ),
                    ))
                    .child(muted(t("add_game.existing_prefix_hint"), p, 11.5));
            }
            let mut proton_col = div()
                .w_full()
                .flex()
                .flex_col()
                .gap(px(6.))
                .child(
                    div()
                        .text_size(px(12.))
                        .text_color(rgb(p.muted))
                        .child(t("add_game.field.proton_dir")),
                );
            if !dialog.installed_protons.is_empty() {
                let display = if dialog.proton_index == 0 {
                    t("add_game.proton.pick_installed")
                } else {
                    dialog
                        .installed_protons
                        .get(dialog.proton_index - 1)
                        .map(|(name, _)| name.clone())
                        .unwrap_or_else(|| t("add_game.proton.pick_installed"))
                };
                proton_col = proton_col.child(
                    combo_display(
                        "add-proton-picker",
                        display,
                        p,
                        cx.listener(|this, _, _, cx| {
                            if let Some(dialog) = this.add_game.as_mut() {
                                dialog.proton_open = !dialog.proton_open;
                                dialog.profile_open = false;
                            }
                            cx.notify();
                        }),
                    ),
                );
                if dialog.proton_open {
                    let installed = dialog.installed_protons.clone();
                    let selected_idx = dialog.proton_index;
                    let mut options = div()
                        .id("add-proton-options")
                        .w_full()
                        .flex()
                        .flex_col()
                        .gap(px(2.))
                        .max_h(px(160.))
                        .overflow_y_scroll()
                        .p(px(4.))
                        .rounded(px(7.))
                        .border_1()
                        .border_color(rgb(p.border))
                        .bg(rgb(p.input));
                    options = options.child(dropdown_row(
                        "add-proton-opt-none",
                        t("add_game.proton.pick_installed"),
                        selected_idx == 0,
                        p,
                        cx.listener(|this, _, _, cx| {
                            if let Some(dialog) = this.add_game.as_mut() {
                                dialog.proton_index = 0;
                                dialog.proton_open = false;
                            }
                            cx.notify();
                        }),
                    ));
                    for (idx, (name, path)) in installed.iter().enumerate() {
                        let option_index = idx + 1;
                        let path_clone = path.clone();
                        options = options.child(dropdown_row(
                            format!("add-proton-opt-{idx}"),
                            name.clone(),
                            selected_idx == option_index,
                            p,
                            cx.listener(move |this, _, _, cx| {
                                if let Some(dialog) = this.add_game.as_mut() {
                                    dialog.proton_index = option_index;
                                    dialog.proton_dir = path_clone.clone();
                                    dialog.proton_open = false;
                                }
                                cx.notify();
                            }),
                        ));
                    }
                    proton_col = proton_col.child(options);
                }
            }
            proton_col = proton_col.child(input_with_browse(
                "add-proton-dir",
                &dialog.proton_dir,
                &t("add_game.field.proton_dir_placeholder"),
                InputField::AddProtonDir,
                Workbench::add_browse_proton,
                cx,
            ));
            new_panel = new_panel.child(proton_col);
            prefix_card = prefix_card.child(new_panel);
        } else if let Some(profile) = dialog.store.profiles.get(dialog.profile_index - 1) {
            let proton_text = if profile.proton_dir.trim().is_empty() {
                t("prefix.proton.not_set")
            } else {
                profile.proton_dir.clone()
            };
            let summary = div()
                .w_full()
                .flex()
                .flex_col()
                .gap(px(6.))
                .px(px(12.))
                .py(px(10.))
                .rounded(px(8.))
                .border_1()
                .border_color(rgb(p.border))
                .bg(rgb(p.card))
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(8.))
                        .child(
                            div()
                                .w(px(70.))
                                .flex_none()
                                .text_size(px(12.))
                                .text_color(rgb(p.muted))
                                .child(t("prefix.label.prefix")),
                        )
                        .child(mono(profile.prefix_root.clone(), p)),
                )
                .child(
                    div()
                        .flex()
                        .items_center()
                        .gap(px(8.))
                        .child(
                            div()
                                .w(px(70.))
                                .flex_none()
                                .text_size(px(12.))
                                .text_color(rgb(p.muted))
                                .child(t("prefix.label.proton")),
                        )
                        .child(mono(proton_text, p)),
                );
            prefix_card = prefix_card.child(summary);
        }
        body = body.child(prefix_card);

        if let Some(error) = &dialog.error {
            body = body.child(
                div()
                    .w_full()
                    .px(px(12.))
                    .py(px(9.))
                    .rounded(px(8.))
                    .border_1()
                    .border_color(rgb(p.attention_border))
                    .bg(rgb(p.attention_surface))
                    .child(
                        div()
                            .text_size(px(12.5))
                            .text_color(rgb(p.attention))
                            .whitespace_normal()
                            .child(SharedString::from(error.clone())),
                    ),
            );
        }

        let header = div()
            .flex_none()
            .flex()
            .flex_col()
            .gap(px(3.))
            .px(px(20.))
            .py(px(15.))
            .bg(rgb(p.top_bar))
            .border_b_1()
            .border_color(rgb(p.border))
            .child(
                div()
                    .text_size(px(17.))
                    .font_weight(FontWeight::SEMIBOLD)
                    .text_color(rgb(p.text))
                    .child(t("add_game.title")),
            )
            .child(muted(t("add_game.subtitle.linux"), p, 12.5));

        let footer = div()
            .flex_none()
            .flex()
            .items_center()
            .justify_end()
            .gap(px(8.))
            .px(px(20.))
            .py(px(12.))
            .bg(rgb(p.top_bar))
            .border_t_1()
            .border_color(rgb(p.border))
            .child(
                styled_button(
                    "add-game-cancel",
                    p,
                    BtnKind::Normal,
                    true,
                    cx.listener(|this, _, _, cx| this.close_add_game(cx)),
                )
                .child(t("confirm.cancel")),
            )
            .child(
                styled_button(
                    "add-game-save",
                    p,
                    BtnKind::Primary,
                    true,
                    cx.listener(|this, _, _, cx| this.save_add_game(cx)),
                )
                .child(t("add_game.save")),
            );

        let card = div()
            .w(px(610.))
            .max_w(px(610.))
            .max_h(relative(0.92))
            .flex()
            .flex_col()
            .rounded(px(10.))
            .border_1()
            .border_color(rgb(p.border))
            .bg(rgb(p.surface))
            .shadow_xl()
            .overflow_hidden()
            .child(header)
            .child(body)
            .child(footer);

        div()
            .id("add-game-overlay")
            .absolute()
            .top(px(0.))
            .left(px(0.))
            .size_full()
            .occlude()
            .bg(rgba(0x00000099))
            .flex()
            .items_center()
            .justify_center()
            .child(card)
    }
}

impl Render for Workbench {
    fn render(&mut self, _window: &mut Window, cx: &mut Context<Self>) -> impl IntoElement {
        let p = *theme::palette(&self.theme);
        let mut root = div()
            .id("workbench-root")
            .track_focus(&self.focus_handle)
            .on_key_down(cx.listener(Self::on_key_down))
            .capture_any_mouse_down(cx.listener(|this, _: &MouseDownEvent, _, _| {
                this.active_input = None;
            }))
            .relative()
            .size_full()
            .flex()
            .flex_col()
            .bg(rgb(p.background))
            .text_color(rgb(p.text));
        root = root
            .child(self.render_top_bar(&p, cx))
            .child(
                div()
                    .flex_1()
                    .min_h(px(0.))
                    .flex()
                    .px(px(20.))
                    .pt(px(16.))
                    .pb(px(14.))
                    .child(self.render_rail(&p, cx))
                    .child(self.render_detail(&p, cx)),
            )
            .child(self.render_status_bar(&p));
        if self.confirm.is_some() {
            root = root.child(self.render_confirm_overlay(&p, cx));
        } else if self.add_game.is_some() {
            root = root.child(self.render_add_game_overlay(&p, cx));
        }
        root
    }
}
