import Foundation

extension DesignStart {
    /// A picture added as a reference (docs/design/design-live.md §6): the path in the project the model reads it by. One
    /// that is in the project is used where it is; any other is copied to design/assets/, under a name nothing there has.
    public static func reference(_ picture: URL, in workspace: Workspace) throws -> String {
        let place = realPath(picture.standardizedFileURL.path), root = workspace.root.path + "/"
        if place.hasPrefix(root) {
            let path = String(place.dropFirst(root.count))
            if workspace.exists(path) { return path }
        }
        let folder = "design/assets"
        let copy = DesignExport.free(picture.lastPathComponent, in: try workspace.resolve(folder), mark: "-")
        let path = folder + "/" + copy.lastPathComponent
        try workspace.write(path, data: Data(contentsOf: picture))
        return path
    }
}
