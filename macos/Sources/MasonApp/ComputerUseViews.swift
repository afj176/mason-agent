import SwiftUI
import AppKit
import ApplicationServices
import CoreGraphics
import MasonCore

// Computer use in the app (docs/design/computer-use.md §7): the one-app ask in the thread (board A), Settings ›
// Computer use (board B), and the strip "Mason is using Paint · Esc to stop" at the top of the screen (board C).

/// Board A: "Let Mason use Paint?", the model's reason, the level and warning lines, and three answers.
struct AppAccessCard: View {
    @EnvironmentObject var model: AppModel
    let pending: PendingChoice

    var lines: [String] { Visible.lines(pending.request.detail).filter { !$0.isEmpty } }
    /// "Let Mason use Paint?" names the app; the letter square falls back to it.
    var appName: String {
        let title = pending.request.title
        guard let start = title.range(of: "use "), title.hasSuffix("?") else { return pending.request.subject }
        return String(title[start.upperBound..<title.index(before: title.endIndex)])
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 8) {
            HStack(alignment: .center, spacing: 12) {
                AppIcon(id: pending.request.subject, name: appName, size: 28)
                Text(Visible.line(pending.request.title)).font(.system(size: Size.ui + 1, weight: .semibold))
            }
            ForEach(Array(lines.enumerated()), id: \.offset) { index, line in
                if ComputerWords.warnings.contains(line) {
                    Label(line, systemImage: "exclamationmark.triangle.fill")
                        .font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.caution)
                } else if index == 0 {
                    Text(line).font(.system(size: Size.ui)).foregroundStyle(Brand.ink).fixedSize(horizontal: false, vertical: true)
                } else {
                    Text(line).font(.system(size: 12)).foregroundStyle(Brand.muted).fixedSize(horizontal: false, vertical: true)
                }
            }
            HStack(spacing: 8) {
                Button(ComputerWords.allowSession) { model.choose(pending, 0) }
                    .keyboardShortcut(.defaultAction)
                    .buttonStyle(ShellButtonStyle(primary: true, size: 13))
                Button(ComputerWords.alwaysAllow) { model.choose(pending, 1) }
                    .buttonStyle(ShellButtonStyle(size: 13))
                    .help("Adds the app to Always-allowed apps in Settings › Computer use.")
                Button(ComputerWords.deny, role: .cancel) { model.choose(pending, 2) }
                    .keyboardShortcut(.cancelAction)
                    .buttonStyle(ShellButtonStyle(size: 13))
            }
            .padding(.top, 4)
        }
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(14)
        .background(Brand.surface, in: RoundedRectangle(cornerRadius: 12))
        .overlay(RoundedRectangle(cornerRadius: 12).stroke(Brand.caution.opacity(0.6), lineWidth: 1))
        .padding(.horizontal, 24).padding(.top, 8)
    }
}

/// The app's own icon, found by its bundle id; an accent square with its first letter when there is none.
struct AppIcon: View {
    let id: String
    let name: String
    var size: CGFloat = 28

    var icon: NSImage? {
        guard let url = NSWorkspace.shared.urlForApplication(withBundleIdentifier: id) else { return nil }
        return NSWorkspace.shared.icon(forFile: url.path)
    }

    var body: some View {
        if let icon {
            Image(nsImage: icon).resizable().interpolation(.high).frame(width: size, height: size)
                .accessibilityHidden(true)
        } else {
            Text(String(name.trimmingCharacters(in: .whitespaces).prefix(1)).uppercased())
                .font(.system(size: size * 0.5, weight: .semibold)).foregroundStyle(.white)
                .frame(width: size, height: size)
                .background(Brand.accent, in: RoundedRectangle(cornerRadius: size * 0.22))
                .accessibilityHidden(true)
        }
    }
}

/// Board B: Settings › Computer use.
struct ComputerUsePane: View {
    @State private var settings = ComputerUseSettings()
    @State private var accessibility = false
    @State private var screenRecording = false
    /// Why the settings can't be read, and why a change couldn't be saved.
    @State private var unread: String?
    @State private var problem: String?

    var body: some View {
        Form {
            if let unread { UnreadFile(unread) }
            Section {
                Toggle(isOn: Binding(get: { settings.enabled }, set: { on in change { $0.enabled = on } })) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(ComputerWords.switchTitle)
                        Text(ComputerWords.switchDetail).font(.callout).foregroundStyle(Brand.muted)
                    }
                }
            }
            Section("Permissions") {
                permissionRow(ComputerWords.accessibility, granted: accessibility, link: ComputerWords.accessibilityLink) {
                    _ = AXIsProcessTrustedWithOptions([kAXTrustedCheckOptionPrompt.takeUnretainedValue() as String: true] as CFDictionary)
                }
                permissionRow(ComputerWords.screenRecording, granted: screenRecording, link: ComputerWords.screenRecordingLink) {
                    _ = CGRequestScreenCaptureAccess()
                }
            }
            Section(ComputerWords.alwaysAllowedTitle) {
                if settings.alwaysAllowed.isEmpty, unread == nil {
                    Text("None yet. Choose Always allow when Mason asks to use an app.").font(.callout).foregroundStyle(Brand.muted)
                }
                ForEach(settings.alwaysAllowed, id: \.id) { app in appRow(app) }
            }
            Section {
                if settings.denied.isEmpty, unread == nil {
                    Text("None.").font(.callout).foregroundStyle(Brand.muted)
                }
                ForEach(settings.denied, id: \.id) { app in appRow(app) }
            } header: {
                Text(ComputerWords.deniedTitle)
            } footer: {
                Text(ComputerWords.deniedDetail).font(.callout).foregroundStyle(Brand.muted)
            }
            Section {
                Toggle(isOn: Binding(get: { settings.showHiddenAppsAfter }, set: { on in change { $0.showHiddenAppsAfter = on } })) {
                    VStack(alignment: .leading, spacing: 2) {
                        Text(ComputerWords.showHiddenTitle)
                        Text(ComputerWords.showHiddenDetail).font(.callout).foregroundStyle(Brand.muted)
                    }
                }
            }
            if let problem {
                Text(problem).font(.callout).foregroundStyle(Brand.critical)
            }
        }
        .formStyle(.grouped)
        .task {
            // The permissions change in System Settings, and the lists when the user answers an ask: read them again
            // every couple of seconds while the page is open.
            while !Task.isCancelled {
                load()
                try? await Task.sleep(for: .seconds(2))
            }
        }
    }

    func permissionRow(_ name: String, granted: Bool, link: String, request: @escaping () -> Void) -> some View {
        HStack {
            Text(name)
            Spacer()
            Text(granted ? ComputerWords.granted : ComputerWords.notGranted)
                .foregroundStyle(granted ? Brand.success : Brand.caution)
            if !granted {
                Button(ComputerWords.openSystemSettings) {
                    request()
                    if let url = URL(string: link) { NSWorkspace.shared.open(url) }
                }
            }
        }
    }

    func appRow(_ app: ComputerAppRef) -> some View {
        HStack(spacing: 8) {
            AppIcon(id: app.id, name: app.name, size: 20)
            Text(app.name)
            Spacer()
            Button(ComputerWords.remove) { change { _ = $0.forget(app.id) }; ComputerAllow.forget(app.id) }
        }
    }

    func load() {
        settings = ComputerUseSettings.load()
        unread = ComputerUseSettings.problem()
        accessibility = AXIsProcessTrusted()
        screenRecording = CGPreflightScreenCaptureAccess()
    }

    func change(_ edit: (inout ComputerUseSettings) -> Void) {
        do { settings = try ComputerUseSettings.update(edit); problem = nil }
        catch { problem = (error as? MasonError)?.description ?? "The setting could not be saved: \(error.localizedDescription)" }
    }
}

/// Board C: a strip at the top of the active display while Mason uses an app. It is Mason's own window, so it never
/// shows in Mason's screenshots, and it does not take focus or clicks.
@MainActor
final class ComputerStrip {
    static let shared = ComputerStrip()
    private var panel: NSPanel?

    func show(_ app: String?) {
        guard let app else { hide(); return }
        let content = NSHostingView(rootView: ComputerStripView(app: app))
        let size = content.fittingSize
        let panel = self.panel ?? {
            let made = NSPanel(contentRect: NSRect(origin: .zero, size: size), styleMask: [.borderless, .nonactivatingPanel], backing: .buffered, defer: true)
            made.isOpaque = false
            made.backgroundColor = .clear
            made.hasShadow = true
            made.level = .statusBar
            made.ignoresMouseEvents = true
            made.collectionBehavior = [.canJoinAllSpaces, .stationary, .ignoresCycle, .fullScreenAuxiliary]
            return made
        }()
        panel.contentView = content
        panel.setContentSize(size)
        let screen = NSScreen.screens.first { NSMouseInRect(NSEvent.mouseLocation, $0.frame, false) } ?? NSScreen.main
        if let frame = screen?.visibleFrame {
            panel.setFrameOrigin(NSPoint(x: frame.midX - size.width / 2, y: frame.maxY - size.height - 8))
        }
        panel.orderFrontRegardless()
        self.panel = panel
    }

    func hide() {
        panel?.orderOut(nil)
    }
}

struct ComputerStripView: View {
    let app: String

    var body: some View {
        HStack(spacing: 10) {
            Circle().fill(Brand.accent).frame(width: 8, height: 8)
            Text(ComputerWords.using(app)).font(.system(size: 13, weight: .semibold)).foregroundStyle(.white)
            Text(ComputerWords.escToStop).font(.system(size: 12)).foregroundStyle(.white.opacity(0.75))
                .padding(.horizontal, 6).padding(.vertical, 2)
                .background(.white.opacity(0.14), in: RoundedRectangle(cornerRadius: 5))
        }
        .padding(.horizontal, 14).padding(.vertical, 8)
        .background(Color.black.opacity(0.82), in: Capsule())
        .accessibilityElement(children: .combine)
        .accessibilityLabel(ComputerWords.using(app) + ". " + ComputerWords.escToStop)
    }
}

/// A computer-use step opened in the thread: one line per action, refusals with ✕; a line with a screenshot opens it.
struct ComputerStepsView: View {
    let steps: [ComputerStep]
    @State private var shown: String?

    var body: some View {
        VStack(alignment: .leading, spacing: 3) {
            ForEach(Array(steps.enumerated()), id: \.offset) { _, step in
                if let shot = step.shot {
                    Button { shown = shown == shot ? nil : shot } label: {
                        HStack(spacing: 6) {
                            Text(step.line).font(.system(size: 12)).foregroundStyle(Brand.ink.opacity(0.85))
                            Image(systemName: "photo").font(.system(size: 10)).foregroundStyle(Brand.muted)
                        }
                    }
                    .buttonStyle(.plain)
                    .help("Show the screenshot")
                    if shown == shot {
                        PictureView(url: URL(fileURLWithPath: shot))
                            .frame(maxWidth: 520, maxHeight: 340, alignment: .leading)
                            .clipShape(RoundedRectangle(cornerRadius: 6))
                    }
                } else {
                    Text(step.line).font(.system(size: 12))
                        .foregroundStyle(step.ok ? Brand.ink.opacity(0.85) : Brand.critical)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        }
        .textSelection(.enabled)
    }
}
