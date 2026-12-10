namespace PTL.Lambda.Shared.Tests;

public class UkClockTests
{
    [Theory]
    [InlineData(2026, 7, 1, 12, 0, 13)] // BST: UTC+1
    [InlineData(2026, 12, 1, 12, 0, 12)] // GMT: UTC+0
    [InlineData(2026, 6, 30, 23, 30, 0)] // 23:30Z on 30 Jun is already 00:30 on 1 Jul in the UK
    public void ToUk_AppliesBritishSummerTime(int year, int month, int day, int hourUtc, int minute, int expectedUkHour)
    {
        var uk = UkClock.ToUk(new DateTime(year, month, day, hourUtc, minute, 0, DateTimeKind.Utc));

        Assert.Equal(expectedUkHour, uk.Hour);
        Assert.Equal(DateTimeKind.Unspecified, uk.Kind);
    }

    [Fact]
    public void ToUk_RollsTheDateForward_WhenUkIsPastMidnightButUtcIsNot()
    {
        var uk = UkClock.ToUk(new DateTime(2026, 6, 30, 23, 30, 0, DateTimeKind.Utc));

        Assert.Equal(new DateTime(2026, 7, 1), uk.Date);
    }

    [Fact]
    public void Now_IsCloseToTheUkConversionOfUtcNow()
    {
        var before = UkClock.ToUk(DateTime.UtcNow);
        var now = UkClock.Now;
        var after = UkClock.ToUk(DateTime.UtcNow);

        Assert.InRange(now, before, after);
    }
}
