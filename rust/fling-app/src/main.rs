mod model;
mod theme;
mod workbench;

use gpui::{
    App, AppContext, Bounds, QuitMode, TaskExt, TitlebarOptions, WindowBounds, WindowOptions, px,
    size,
};
use gpui_platform::application;
use workbench::Workbench;

fn main() {
    application()
        .with_quit_mode(QuitMode::LastWindowClosed)
        .run(|cx: &mut App| {
            let bounds = Bounds::centered(None, size(px(1140.), px(736.)), cx);
            cx.open_window(
                WindowOptions {
                    window_bounds: Some(WindowBounds::Windowed(bounds)),
                    titlebar: Some(TitlebarOptions {
                        title: Some("FLiNG Launcher".into()),
                        ..Default::default()
                    }),
                    app_id: Some("fling-launcher".to_string()),
                    window_min_size: Some(size(px(920.), px(580.))),
                    ..Default::default()
                },
                |window, cx| {
                    let view = cx.new(|cx| Workbench::new(window, cx));
                    view.update(cx, |view, cx| view.start(cx));
                    view
                },
            )
            .detach_and_log_err(cx);
            cx.activate(true);
        });
}
