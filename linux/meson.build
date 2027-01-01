# Mason Agent for Linux: a C++ engine (masoncore), the mason command line tool and the GTK 4 / libadwaita app.
#   meson setup builddir && meson compile -C builddir && meson test -C builddir
# Use -Dapp=false to build only the engine and command line (no GTK needed).
project('mason-agent', 'cpp',
  version: '2.42.0',
  default_options: ['cpp_std=c++20', 'warning_level=2', 'buildtype=debugoptimized'],
  meson_version: '>= 1.1')

fs = import('fs')
curl = dependency('libcurl')
json = dependency('nlohmann_json')
threads = dependency('threads')
# AT-SPI lets Mason read and operate a window the user attaches. Without it the build has no window tools.
atspi = dependency('atspi-2', required: false)
gobject = dependency('gobject-2.0', required: atspi.found())
core_args = atspi.found() ? ['-DMASON_HAVE_ATSPI'] : []
# Computer use (docs/design/computer-use.md): on X11, Xlib pictures and XTest input with XRandR for the displays; on
# Wayland, the desktop portals over GDBus with gdk-pixbuf to read their screenshots. zlib makes the pictures small.
x11 = dependency('x11', required: false)
xtst = dependency('xtst', required: false)
xrandr = dependency('xrandr', required: false)
if x11.found() and xtst.found() and xrandr.found()
  core_args += ['-DMASON_HAVE_X11', '-DMASON_HAVE_XTEST']
endif
gio = dependency('gio-2.0', required: false)
if gio.found()
  core_args += '-DMASON_HAVE_GIO'
endif
pixbuf = dependency('gdk-pixbuf-2.0', required: false)
if pixbuf.found()
  core_args += '-DMASON_HAVE_PIXBUF'
endif
zlib = dependency('zlib', required: false)
if zlib.found()
  core_args += '-DMASON_HAVE_ZLIB'
endif

core_sources = files(
  'core/util.cpp', 'core/workspace.cpp', 'core/session.cpp', 'core/session_lock.cpp', 'core/open_sessions.cpp', 'core/model.cpp',
  'core/shell.cpp', 'core/harness.cpp', 'core/tools.cpp', 'core/browser.cpp', 'core/planning.cpp', 'core/computer.cpp', 'core/computer_linux.cpp', 'core/review.cpp', 'core/transfer.cpp', 'core/turn_places.cpp', 'core/secrets.cpp', 'core/sanitized.cpp', 'core/navigation.cpp', 'core/language.cpp', 'core/generation.cpp', 'core/gpu.cpp', 'core/notes.cpp', 'core/palette.cpp', 'core/script.cpp', 'core/experiments.cpp', 'core/delivery.cpp', 'core/background.cpp', 'core/preview.cpp', 'core/network.cpp', 'core/policy.cpp', 'core/saved_rules.cpp', 'core/visible.cpp', 'core/bundles.cpp', 'core/browse.cpp', 'core/changes_card.cpp', 'core/mcp.cpp', 'core/mcp_messages.cpp', 'core/mcp_environment.cpp', 'core/mcp_links.cpp', 'core/mcp_import.cpp', 'core/web.cpp', 'core/search_settings.cpp', 'core/catalogue.cpp', 'core/chat.cpp', 'core/schedules.cpp', 'core/agent.cpp', 'core/models.cpp', 'core/gguf_file.cpp', 'core/model_memory.cpp', 'core/theme.cpp', 'core/scenes.cpp', 'core/access.cpp', 'core/asks.cpp', 'core/updates.cpp', 'core/abilities.cpp', 'core/gpu_lock.cpp', 'core/helpers.cpp', 'core/models_view.cpp', 'core/model_card.cpp', 'core/model_panels.cpp', 'core/engine_devices.cpp', 'core/model_needs.cpp', 'core/model_sizes.cpp', 'core/keep.cpp', 'core/live.cpp', 'core/downloads.cpp', 'core/model_updates.cpp', 'core/download_retry.cpp', 'core/fit_check.cpp', 'core/hub_header.cpp', 'core/least_used.cpp', 'core/discover.cpp', 'core/discover_reader.cpp', 'core/visuals.cpp', 'core/step_out.cpp', 'core/file_mentions.cpp', 'core/edits.cpp', 'core/sandbox.cpp', 'core/ignore.cpp', 'core/instructions.cpp', 'core/patch.cpp', 'core/patch_places.cpp', 'core/hooks.cpp', 'core/documents.cpp', 'core/mcp_oauth.cpp', 'core/json_schema.cpp', 'core/git_state.cpp', 'core/design.cpp', 'core/design_board.cpp', 'core/design_look.cpp', 'core/design_look.cpp', 'core/design_live.cpp',
  'core/numbers.cpp',
  'core/run_answers.cpp', 'core/tool_failure.cpp',
  'core/rx.cpp',
  'core/sandbox_worktree.cpp',
  'core/session_changes.cpp',
  'core/written_json.cpp', 'core/prompt_size.cpp', 'core/written_calls.cpp',
  'core/own_git.cpp',
  'core/snapshot_compare.cpp',
  'core/put_back.cpp',
  'core/other_changes.cpp',
  'core/message_box.cpp',
  'core/background_command.cpp',
  'core/saved_prompts.cpp', 'core/engine_options.cpp',
  'core/trust.cpp', 'core/imports.cpp', 'core/project_command.cpp', 'core/sandbox_git.cpp', 'core/stand_ins.cpp',
  'core/chat_context.cpp',
  'core/saved_file.cpp',
  'core/programs.cpp',
  'core/project_choices.cpp',
  'core/reply_repeats.cpp',
)
version_define = '-DMASON_VERSION="' + meson.project_version() + '"'
core = static_library('masoncore', core_sources, dependencies: [curl, json, threads, atspi, gobject, x11, xtst, xrandr, gio, pixbuf, zlib], cpp_args: core_args + [version_define])
core_dep = declare_dependency(link_with: core, include_directories: include_directories('core'), dependencies: [curl, json, threads, atspi, gobject, x11, xtst, xrandr, gio, pixbuf, zlib])

executable('mason', files('cli/main.cpp', 'cli/discover.cpp', 'cli/trust_question.cpp'), dependencies: core_dep, cpp_args: version_define, install: true)

# The Python program that serves Transformers weights, and the list of architectures it accepts.
install_data('../windows/scripts/Serve-Transformers.py', '../windows/scripts/ModelAdapters.json', install_dir: get_option('datadir') / 'mason-agent' / 'transformers')

# Jedi and the TypeScript compiler for inspect_symbol. packaging/prepare-language-tools.sh fetches the pinned
# versions into linux/language-tools; without that folder the tool is simply not offered.
install_data('../windows/scripts/language-tools/python-symbols.py', '../windows/scripts/language-tools/typescript-symbols.cjs', install_dir: get_option('datadir') / 'mason-agent' / 'language-tools')
if fs.is_dir('language-tools/python')
  install_subdir('language-tools/python', install_dir: get_option('datadir') / 'mason-agent' / 'language-tools')
endif
if fs.is_dir('language-tools/typescript')
  install_subdir('language-tools/typescript', install_dir: get_option('datadir') / 'mason-agent' / 'language-tools')
endif

# The tests read the cases every platform shares (shared/tests) from the source tree.
shared_source_define = '-DMASON_SHARED_SOURCE="' + (meson.project_source_root() / '..' / 'shared') + '"'
# Where the app shows pages in a web view, WebKit itself reads the rules they load by (tests/page_rules_webkit.cpp).
rules_webkit = get_option('app') ? dependency('webkitgtk-6.0', required: false) : dependency('', required: false)
rules_sources = rules_webkit.found() ? files('tests/page_rules_webkit.cpp') : []
rules_args = rules_webkit.found() ? ['-DMASON_HAVE_WEBKIT'] : []
# The tests are one long file, which the compiler reads four times as fast when it doesn't optimize it. What they test is
# the engine, built like the one that ships.
tests = executable('mason-tests', files('tests/tests.cpp'), rules_sources, dependencies: [core_dep, rules_webkit], cpp_args: [shared_source_define] + rules_args,
  override_options: ['optimization=0', 'b_lto=false'])
# A busy build machine (the release packaging runs beside other jobs) can be slow to start a headless browser, so the
# tests give each browser two minutes instead of the usual 45 seconds, and the whole run room for that.
test('engine', tests, timeout: 900, env: ['MASON_BROWSER_SECONDS=120'])

if get_option('app')
  gtkmm = dependency('gtkmm-4.0', version: '>= 4.10')
  adwaita = dependency('libadwaita-1', version: '>= 1.4')
  # The Website panel shows pages in a WebKitGTK view. Without it the app still builds, and pages open in the user's browser.
  webkit = dependency('webkitgtk-6.0', required: false)
  app_args = webkit.found() ? ['-DMASON_HAVE_WEBKIT'] : []
  # Hugging Face sends makers' pictures as WebP, which GTK doesn't read itself. Without it their first letter shows.
  webp = dependency('libwebp', required: false)
  app_args += webp.found() ? ['-DMASON_HAVE_WEBP'] : []
  gnome = import('gnome')
  app_resources = gnome.compile_resources('mason-resources', 'app/mason.gresource.xml', source_dir: ['packaging', '../windows/src/MasonAgent/Assets'])
  app_sources = files('app/main.cpp', 'app/window.cpp', 'app/style.cpp', 'app/models_page.cpp', 'app/models_panels.cpp', 'app/models_files.cpp', 'app/newer_version.cpp', 'app/models_engine.cpp', 'app/model_menu.cpp', 'app/discover_state.cpp', 'app/discover_page.cpp', 'app/discover_model.cpp', 'app/chat_page.cpp', 'app/settings_page.cpp', 'app/controller.cpp', 'app/controller_models.cpp', 'app/controller_messages.cpp', 'app/update_card.cpp', 'app/panels.cpp', 'app/notes_tray.cpp', 'app/access_tools.cpp', 'app/changes_card.cpp', 'app/controller_keep.cpp', 'app/review_panel.cpp', 'app/design_panel.cpp', 'app/design_canvas.cpp', 'app/design_look.cpp', 'app/design_live.cpp', 'app/live_view.cpp', 'app/rich_view.cpp', 'app/rule_widgets.cpp', 'app/steps_view.cpp', 'app/thread_actions.cpp', 'app/asks_panel.cpp', 'app/files_panel.cpp', 'app/computer_ui.cpp')
  app_sources += files('app/loopback_gate.cpp')
  # Follows links in that view on a screen (tests/page_links_webkit.cpp); without one the test is skipped.
  if webkit.found()
    page_links = executable('mason-page-links', files('tests/page_links_webkit.cpp', 'app/loopback_gate.cpp'), dependencies: [core_dep, webkit], include_directories: include_directories('app'), cpp_args: app_args)
    test('links in project pages', page_links, timeout: 180)
  endif
  app_sources += files('app/trust_question.cpp')
  # A small GTK window for the computer-use end-to-end check (tests/computer-fixture.c); never installed.
  if add_languages('c', required: false, native: false)
    executable('mason-computer-fixture', files('tests/computer-fixture.c'), dependencies: dependency('gtk4'), install: false)
  endif
  executable('mason-agent', app_sources, app_resources, dependencies: [core_dep, gtkmm, adwaita, webkit, webp], cpp_args: app_args, install: true)
  install_data('packaging/site.masonagent.MasonAgent.desktop', install_dir: get_option('datadir') / 'applications')
  install_data('packaging/site.masonagent.MasonAgent.metainfo.xml', install_dir: get_option('datadir') / 'metainfo')
  install_data('packaging/site.masonagent.MasonAgent.png', install_dir: get_option('datadir') / 'icons/hicolor/512x512/apps')
endif
