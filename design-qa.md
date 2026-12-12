# Mason Design canvas review

## Windows visual result

final result: passed

The [combined mockup](docs/images/design-canvas/target.png) shows two stacked views of the design pane at 894 × 1760 pixels. The native captures show the whole WinUI application at 2400 × 1544 pixels and 150% display scaling. Mason requests a 1600 × 1000 effective-pixel client area. The canvas area is approximately 1020 × 854 CSS pixels. I compared the right pane in each capture to the corresponding half of the mockup, accounting for the 1.5× display density. The mockup has no recorded CSS viewport or device scale.

The fixture uses four HTML pages of different lengths with a shared navigation bar and labeled footers. Its content differs from the illustrated concept and the original six-frame user project. The comparison covers the canvas UI and layout, including the toolbar, labels and connectors.

## Findings

- [Pages](docs/images/design-canvas/pages-dark.png) shows four aligned headers and four distinct footer positions. The gutters stay clear. The link counts sit on the caption line, outside each page. The start page appears first, followed by the remaining files in project order.
- [Flow](docs/images/design-canvas/flow-dark.png) shows one outlined source and three direct destinations. Each connection has two endpoint dots and a readable label between columns. No curve crosses a page or another curve. The [light theme](docs/images/design-canvas/flow-light.png) uses the corresponding darker accent.
- The full-resolution captures were sufficient to inspect the filenames, footer boundaries and endpoints directly. Native typography and colors match the rest of Mason. The toolbar retains All, Knobs and the zoom percentage. Link counts use text. The project supplies the preview imagery.

## Iterations

1. P2 on the first Flow capture. Fitting destinations individually produced uneven widths and truncated the menu filename.
2. The revised layout fits the stack at one width and drops the HTML extension in compact captions. The new captures show aligned edges with menu, about and visit readable in both themes. No remaining blocking visual findings in these states.

## Validation limits

The native comparison covers Windows. Layout tests cover device filtering, a second row, duplicate and missing links, different source pages and viewport isolation. Native visual verification remains open for Linux GTK and macOS SwiftUI. Extremely tall pages, viewport-dependent CSS and content inside independently scrolling containers still warrant project-specific testing.
