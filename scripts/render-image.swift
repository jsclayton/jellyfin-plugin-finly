// Renders the plugin's image, assets/plugin-image.svg, to the PNG the zip ships, with macOS's own
// SVG renderer (NSImage). The SVG has no text: its wordmark is outlines, so no font is needed.
//
//   swift scripts/render-image.swift <in.svg> <out.png> <width in pixels>
import AppKit

let args = CommandLine.arguments
guard args.count == 4, let image = NSImage(contentsOfFile: args[1]), let width = Int(args[3]), width > 0 else {
    FileHandle.standardError.write("usage: render-image.swift <in.svg> <out.png> <width px>\n".data(using: .utf8)!)
    exit(2)
}
let height = Int((Double(width) * image.size.height / image.size.width).rounded())
let rep = NSBitmapImageRep(
    bitmapDataPlanes: nil, pixelsWide: width, pixelsHigh: height, bitsPerSample: 8, samplesPerPixel: 4,
    hasAlpha: true, isPlanar: false, colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
rep.size = NSSize(width: width, height: height)
NSGraphicsContext.saveGraphicsState()
NSGraphicsContext.current = NSGraphicsContext(bitmapImageRep: rep)
NSGraphicsContext.current?.imageInterpolation = .high
image.draw(in: NSRect(x: 0, y: 0, width: width, height: height))
NSGraphicsContext.restoreGraphicsState()
try rep.representation(using: .png, properties: [:])!.write(to: URL(fileURLWithPath: args[2]))
print("\(args[2]): \(width)x\(height)")
