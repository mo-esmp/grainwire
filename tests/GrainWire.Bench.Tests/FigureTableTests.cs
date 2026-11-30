namespace GrainWire.Bench.Tests;

public class FigureTableTests
{
    [Fact]
    public void The_median_of_three_runs_is_the_middle_one_whatever_their_order()
    {
        Assert.Equal(5.2, FigureTable.Median([9.9, 5.2, 4.8]));
        Assert.Equal(5.2, FigureTable.Median([4.8, 5.2, 9.9]));
    }

    [Fact]
    public void The_median_of_an_even_number_of_runs_is_the_mean_of_the_middle_two()
    {
        Assert.Equal(6, FigureTable.Median([10, 4, 8, 2]));
    }

    [Fact]
    public void The_median_of_one_run_is_that_run_and_of_none_is_an_error()
    {
        Assert.Equal(7, FigureTable.Median([7]));
        Assert.Throws<ArgumentException>(() => FigureTable.Median([]));
    }

    [Fact]
    public void The_median_does_not_reorder_the_runs_it_was_given()
    {
        double[] runs = [3, 1, 2];
        FigureTable.Median(runs);
        Assert.Equal([3, 1, 2], runs);
    }

    [Fact]
    public void The_table_has_a_row_for_each_figure_a_column_for_each_run_and_the_median()
    {
        string[] table =
        [
            .. FigureTable.Render(
            [
                [new Figure("p95 (ms)", 15.24), new Figure("Commands", 29_910, "N0")],
                [new Figure("p95 (ms)", 14.81), new Figure("Commands", 29_934, "N0")],
                [new Figure("p95 (ms)", 19.06), new Figure("Commands", 29_871, "N0")],
            ]),
        ];

        Assert.Equal(
            [
                "| Figure | Run 1 | Run 2 | Run 3 | Median |",
                "|---|---|---|---|---|",
                "| p95 (ms) | 15.2 | 14.8 | 19.1 | 15.2 |",
                "| Commands | 29,910 | 29,934 | 29,871 | 29,910 |",
            ],
            table);
    }

    [Fact]
    public void A_run_that_stopped_before_a_figure_shows_a_dash_and_the_median_is_of_the_runs_that_have_it()
    {
        string[] table =
        [
            .. FigureTable.Render(
            [
                [new Figure("Setup (s)", 5), new Figure("p50 (ms)", 4)],
                [new Figure("Setup (s)", 7)],
                [new Figure("Setup (s)", 6), new Figure("p50 (ms)", 8)],
            ]),
        ];

        Assert.Equal("| Setup (s) | 5.0 | 7.0 | 6.0 | 6.0 |", table[2]);
        Assert.Equal("| p50 (ms) | 4.0 | – | 8.0 | 6.0 |", table[3]);
    }

    [Fact]
    public void No_runs_give_no_table()
    {
        Assert.Empty(FigureTable.Render([]));
    }
}
