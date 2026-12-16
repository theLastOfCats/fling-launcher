//! Semantic colour palette ported from `FlingLauncher/App.axaml` (`Theme*Brush` resources).

#[derive(Clone, Copy)]
pub struct Palette {
    pub background: u32,
    pub surface: u32,
    pub card: u32,
    pub top_bar: u32,
    pub input: u32,
    pub border: u32,
    pub border_strong: u32,
    pub text: u32,
    pub muted: u32,
    pub subtle: u32,
    pub action: u32,
    pub action_fill: u32,
    pub action_fill_hover: u32,
    pub action_fill_pressed: u32,
    pub on_action: u32,
    pub success: u32,
    pub success_surface: u32,
    pub success_border: u32,
    pub attention: u32,
    pub attention_surface: u32,
    pub attention_border: u32,
    pub danger: u32,
    pub danger_surface: u32,
    pub danger_border: u32,
    pub badge: u32,
    pub control: u32,
    pub control_hover: u32,
    pub control_pressed: u32,
    pub ghost_hover: u32,
    pub selection: u32,
    pub selection_hover: u32,
    pub selected_border: u32,
    pub row_hover: u32,
    pub track: u32,
}

pub fn load() -> String {
    fling_core::theme::load()
}

pub fn save(theme: &str) {
    fling_core::theme::save(theme);
}

pub const DARK: Palette = Palette {
    background: 0x10161D,
    surface: 0x151D26,
    card: 0x19232E,
    top_bar: 0x0D131A,
    input: 0x0E151C,
    border: 0x233140,
    border_strong: 0x31455A,
    text: 0xE6EEF5,
    muted: 0x93A8BD,
    subtle: 0x74899E,
    action: 0x6AB8FF,
    action_fill: 0x6AB8FF,
    action_fill_hover: 0x88C8FF,
    action_fill_pressed: 0x50A4F0,
    on_action: 0x0A141E,
    success: 0x56D4A0,
    success_surface: 0x132B24,
    success_border: 0x1F4A3D,
    attention: 0xF6B868,
    attention_surface: 0x2A2115,
    attention_border: 0x4D391F,
    danger: 0xF28585,
    danger_surface: 0x2D181B,
    danger_border: 0x522A30,
    badge: 0x1D2A38,
    control: 0x192430,
    control_hover: 0x213040,
    control_pressed: 0x141E28,
    ghost_hover: 0x1E2C3A,
    selection: 0x1E3245,
    selection_hover: 0x243B50,
    selected_border: 0x395A78,
    row_hover: 0x1B2734,
    track: 0x233140,
};

pub const LIGHT: Palette = Palette {
    background: 0xEDF2F7,
    surface: 0xFFFFFF,
    card: 0xFFFFFF,
    top_bar: 0xF8FAFC,
    input: 0xF8FAFC,
    border: 0xD5E0EA,
    border_strong: 0xB6C6D6,
    text: 0x121E29,
    muted: 0x4F6274,
    subtle: 0x65788B,
    action: 0x1866A6,
    action_fill: 0x1B6CAE,
    action_fill_hover: 0x237AC1,
    action_fill_pressed: 0x15588E,
    on_action: 0xFFFFFF,
    success: 0x157A52,
    success_surface: 0xE7F7F0,
    success_border: 0xB5E2CE,
    attention: 0x965000,
    attention_surface: 0xFDF3E3,
    attention_border: 0xE8C794,
    danger: 0xB83232,
    danger_surface: 0xFCEAEA,
    danger_border: 0xEBC1C1,
    badge: 0xEBF1F6,
    control: 0xFFFFFF,
    control_hover: 0xF1F6FB,
    control_pressed: 0xE4EDF5,
    ghost_hover: 0xEEF4FA,
    selection: 0xE2EFFA,
    selection_hover: 0xD5E7F7,
    selected_border: 0x9EC0DD,
    row_hover: 0xF2F7FB,
    track: 0xDCE6F0,
};

pub fn palette(theme: &str) -> &'static Palette {
    if theme == "light" {
        &LIGHT
    } else {
        &DARK
    }
}
