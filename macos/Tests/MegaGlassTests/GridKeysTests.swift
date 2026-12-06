import Testing
@testable import MegaGlass

@Suite struct GridKeysTests {
    /// 10 items in rows of 4: the last row has 2 items (8 and 9).
    @Test(arguments: [
        (5, GridKeys.Direction.left, 4), (5, .right, 6), (5, .up, 1), (5, .down, 9),
        (3, .right, 4), (4, .left, 3), (4, .down, 8), (8, .up, 4),
    ])
    func anArrowKeyMovesByOneItemOrOneRow(from: Int, direction: GridKeys.Direction, expected: Int) {
        #expect(GridKeys.target(from: from, direction, columns: 4, count: 10) == expected)
    }

    @Test func aMoveStopsAtTheEdgesOfTheGrid() {
        #expect(GridKeys.target(from: 0, .left, columns: 4, count: 10) == nil)
        #expect(GridKeys.target(from: 9, .right, columns: 4, count: 10) == nil)
        #expect(GridKeys.target(from: 2, .up, columns: 4, count: 10) == nil)
        #expect(GridKeys.target(from: 8, .down, columns: 4, count: 10) == nil)
        #expect(GridKeys.target(from: nil, .down, columns: 4, count: 0) == nil)
    }

    @Test func downFromAboveAShortLastRowGoesToTheLastItem() {
        #expect(GridKeys.target(from: 6, .down, columns: 4, count: 10) == 9)
        #expect(GridKeys.target(from: 7, .down, columns: 4, count: 10) == 9)
    }

    @Test func theFirstKeySelectsTheFirstOrTheLastItem() {
        #expect(GridKeys.target(from: nil, .right, columns: 4, count: 10) == 0)
        #expect(GridKeys.target(from: nil, .down, columns: 4, count: 10) == 0)
        #expect(GridKeys.target(from: nil, .left, columns: 4, count: 10) == 9)
        #expect(GridKeys.target(from: nil, .up, columns: 4, count: 10) == 9)
    }

    @Test func aGridThatIsTooNarrowHasOneColumn() {
        #expect(GridKeys.target(from: 1, .down, columns: 0, count: 3) == 2)
    }
}
