import Foundation

/// Whole numbers from numbers a model, a server or a file gave (docs/design/review-fixes.md §10). `Int(number)` ends
/// the program when the number is not finite or does not fit, so these are the only way from such a number to an `Int`.
extension Int {
    /// The largest number taken as it was given: far past anything Mason counts, times or draws, and small enough that
    /// adding to it or multiplying it by a few hundred still fits.
    public static let largestGiven = 1_000_000_000_000_000

    /// The whole part of `number`, or nil when it is not finite or beyond ±1e15.
    public init?(given number: Double) {
        guard number.isFinite, abs(number) <= 1e15 else { return nil }
        self = Int(number)
    }

    /// The whole part of `number`, kept within ±1e15; 0 for one that is not a number.
    public init(bounded number: Double) {
        self = number.isNaN ? 0 : Int(Swift.min(1e15, Swift.max(-1e15, number)))
    }

    /// The number itself, kept within ±1e15, so that the next addition cannot run over.
    public init(bounded number: Int) { self = Swift.min(Int.largestGiven, Swift.max(-Int.largestGiven, number)) }
}
