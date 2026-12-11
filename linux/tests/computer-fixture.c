// A small GTK window for the computer-use end-to-end check (docs/design/computer-use.md): a button, a text entry, a
// password entry and a canvas. The window's title shows what is in the text entry ("Fixture: hello"), and the
// button's presses, so a check outside the window (xdotool getwindowname) can see what Mason typed and clicked.
#include <gtk/gtk.h>

static GtkWidget* window;
static GtkWidget* entry;
static int presses;

static void update_title(void) {
    char title[512];
    g_snprintf(title, sizeof title, "Fixture: %s | presses %d", gtk_editable_get_text(GTK_EDITABLE(entry)), presses);
    gtk_window_set_title(GTK_WINDOW(window), title);
}

static void on_changed(GtkEditable* editable, gpointer data) {
    (void)editable;
    (void)data;
    update_title();
}

static void on_pressed(GtkButton* button, gpointer data) {
    (void)button;
    (void)data;
    presses++;
    update_title();
}

static void draw(GtkDrawingArea* area, cairo_t* cr, int width, int height, gpointer data) {
    (void)area;
    (void)data;
    cairo_set_source_rgb(cr, 0.95, 0.85, 0.4);
    cairo_rectangle(cr, 0, 0, width, height);
    cairo_fill(cr);
    cairo_set_source_rgb(cr, 0.2, 0.4, 0.8);
    cairo_rectangle(cr, width / 4.0, height / 4.0, width / 2.0, height / 2.0);
    cairo_fill(cr);
}

static void activate(GtkApplication* app, gpointer data) {
    (void)data;
    window = gtk_application_window_new(app);
    gtk_window_set_default_size(GTK_WINDOW(window), 520, 420);
    GtkWidget* box = gtk_box_new(GTK_ORIENTATION_VERTICAL, 10);
    gtk_widget_set_margin_start(box, 16);
    gtk_widget_set_margin_end(box, 16);
    gtk_widget_set_margin_top(box, 16);
    gtk_widget_set_margin_bottom(box, 16);
    GtkWidget* button = gtk_button_new_with_label("Press me");
    g_signal_connect(button, "clicked", G_CALLBACK(on_pressed), NULL);
    entry = gtk_entry_new();
    gtk_entry_set_placeholder_text(GTK_ENTRY(entry), "Type here");
    g_signal_connect(entry, "changed", G_CALLBACK(on_changed), NULL);
    GtkWidget* secret = gtk_password_entry_new();
    GtkWidget* canvas = gtk_drawing_area_new();
    gtk_widget_set_vexpand(canvas, TRUE);
    gtk_drawing_area_set_draw_func(GTK_DRAWING_AREA(canvas), draw, NULL, NULL);
    gtk_box_append(GTK_BOX(box), button);
    gtk_box_append(GTK_BOX(box), entry);
    gtk_box_append(GTK_BOX(box), secret);
    gtk_box_append(GTK_BOX(box), canvas);
    gtk_window_set_child(GTK_WINDOW(window), box);
    update_title();
    gtk_window_present(GTK_WINDOW(window));
    gtk_widget_grab_focus(entry);
}

int main(int argc, char** argv) {
    GtkApplication* app = gtk_application_new("site.masonagent.ComputerFixture", G_APPLICATION_NON_UNIQUE);
    g_signal_connect(app, "activate", G_CALLBACK(activate), NULL);
    const int status = g_application_run(G_APPLICATION(app), argc, argv);
    g_object_unref(app);
    return status;
}
