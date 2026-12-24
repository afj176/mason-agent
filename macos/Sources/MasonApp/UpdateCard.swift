import SwiftUI
import MasonCore

/// "A new Mason is out" (updates-models.md, A): the card at the foot of the sidebar, above Add project and Settings.
/// 236 px wide, sidebar-tinted, 1 px hairline, 10 px radius, 10 px padding; title 13 semibold, body 12 muted, 28 px
/// actions. It hides itself when there is nothing to say. The shell places it.
struct UpdateCard: View {
    @EnvironmentObject var model: AppModel

    var body: some View {
        switch model.updateCard {
        case .hidden:
            EmptyView()
        case .available(let release):
            card(AppUpdate.availableTitle(release.version), body: release.notes.isEmpty ? nil : release.notes) {
                accentButton(AppUpdate.update) { model.startUpdateDownload() }
                linkButton(AppUpdate.whatsNew) { model.openUpdatePage() }
                Spacer(minLength: 0)
                quietButton(AppUpdate.later) { model.dismissUpdate() }
            }
        case .downloading(let version, let done, let total):
            VStack(alignment: .leading, spacing: 8) {
                title(AppUpdate.downloadingTitle(version))
                UpdateProgressBar(fraction: total > 0 ? Double(done) / Double(total) : 0)
                    .accessibilityLabel(AppUpdate.downloadingTitle(version))
                    .accessibilityValue(AppUpdate.progressText(done, total))
                HStack(spacing: 6) {
                    Text(total > 0 ? AppUpdate.progressText(done, total) : "").font(.system(size: 12)).foregroundStyle(Brand.muted).monospacedDigit()
                    Spacer(minLength: 0)
                    linkButton(AppUpdate.cancel) { model.cancelUpdateDownload() }
                }
            }
            .modifier(UpdateCardFrame())
        case .ready(let version):
            card(AppUpdate.readyTitle, body: model.waitingUpdate.whenQuitting ? AppUpdate.quittingBody(version) : AppUpdate.readyBody) {
                accentButton(model.runWorking || model.restartPending ? AppUpdate.restartAfterRun : AppUpdate.restartNow) { model.restartForUpdate() }
                    .disabled(model.restartPending)
                if !model.waitingUpdate.whenQuitting { quietButton(AppUpdate.whenIQuit) { model.installUpdateWhenQuitting() } }
                Spacer(minLength: 0)
            }
        case .failed(_, let reason):
            card(AppUpdate.failedTitle, body: reason) {
                plainButton(AppUpdate.tryAgain) { model.startUpdateDownload() }
                linkButton(AppUpdate.downloadPage) { model.openUpdatePage() }
                Spacer(minLength: 0)
            }
        }
    }

    func card<Actions: View>(_ heading: String, body: String?, @ViewBuilder actions: () -> Actions) -> some View {
        VStack(alignment: .leading, spacing: 8) {
            title(heading)
            if let body {
                Text(body).font(.system(size: 12)).foregroundStyle(Brand.muted).lineSpacing(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            HStack(spacing: 6) { actions() }
        }
        .modifier(UpdateCardFrame())
    }

    func title(_ text: String) -> some View {
        Text(text).font(.system(size: 13, weight: .semibold)).foregroundStyle(Brand.ink).lineLimit(2)
    }

    func accentButton(_ label: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(label).font(.system(size: 12, weight: .medium)).foregroundStyle(Brand.onAccent)
                .padding(.horizontal, 10).frame(height: 28)
                .background(Brand.accent, in: RoundedRectangle(cornerRadius: 6))
        }
        .buttonStyle(.plain)
    }

    func plainButton(_ label: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(label).font(.system(size: 12)).foregroundStyle(Brand.ink)
                .padding(.horizontal, 10).frame(height: 28)
                .background(Brand.surface, in: RoundedRectangle(cornerRadius: 6))
                .overlay(RoundedRectangle(cornerRadius: 6).strokeBorder(Brand.seam))
        }
        .buttonStyle(.plain)
    }

    func linkButton(_ label: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(label).font(.system(size: 12)).foregroundStyle(Brand.accent).padding(.horizontal, 6).frame(height: 28)
        }
        .buttonStyle(.plain)
    }

    func quietButton(_ label: String, action: @escaping () -> Void) -> some View {
        Button(action: action) {
            Text(label).font(.system(size: 12)).foregroundStyle(Brand.muted).padding(.horizontal, 6).frame(height: 28)
        }
        .buttonStyle(.plain)
    }
}

/// The card's outline: the sidebar's width inside its padding (236 px at 252), sidebar tint, 1 px hairline, 10 px
/// radius and padding. It follows the sidebar when its edge is dragged.
private struct UpdateCardFrame: ViewModifier {
    func body(content: Content) -> some View {
        content
            .padding(10)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(Brand.sidebar, in: RoundedRectangle(cornerRadius: 10))
            .overlay(RoundedRectangle(cornerRadius: 10).strokeBorder(Brand.seam, lineWidth: 1))
    }
}

/// A 4 px progress bar in the accent colour.
private struct UpdateProgressBar: View {
    let fraction: Double
    var body: some View {
        GeometryReader { geometry in
            ZStack(alignment: .leading) {
                RoundedRectangle(cornerRadius: 2).fill(Brand.seam)
                RoundedRectangle(cornerRadius: 2).fill(Brand.accent).frame(width: geometry.size.width * min(1, max(0, fraction)))
            }
        }
        .frame(height: 4)
    }
}
