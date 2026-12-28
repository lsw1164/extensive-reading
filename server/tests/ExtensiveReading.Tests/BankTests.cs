using ExtensiveReading.Core;

namespace ExtensiveReading.Tests;

public class BankTests
{
    /// <summary>Same layout as a real KakaoBank export, with made-up people. Rows are "at,kind,amount,balance,type,payer".</summary>
    public static string Csv(string from, string asked, params string[] rows) => string.Join("\n",
        [",카카오뱅크 거래내역,,,,,,", ",,,,,,,", $",성명,홍길동,,조회기간,{from} - {asked[..10]},,", $",계좌번호,****-**-***0000,,요청일시,{asked},,",
         ",※ 금액앞에 '-' 표시는 출금 금액입니다.,,,,,,", ",거래일시,구분,거래금액,거래 후 잔액,거래구분,내용,메모", .. rows.Select(r => "," + r + ",")]);

    [Fact]
    public void Reads_a_kakaobank_export()
    {
        var s = BankStatement.Parse(Csv("2027.01.01", "2027.01.18 06:00:00",
            "2027.01.12 21:31:14,입금,\"6,000\",\"10,000\",일반입금,\"김하늘, \"\"2주\"\"\"", "2027.01.13 00:00:00,출금,\"-4,000\",\"6,000\",일반이체,회식비",
            "2027.01.14 05:00:00,입금,29,\"6,029\",예금이자,입출금통장 이자").Replace("\n", "\r\n"));
        Assert.Equal(("****-**-***0000", new DateOnly(2027, 1, 1), DateTimeOffset.Parse("2027-01-18T06:00+09:00")), (s.Account, s.From, s.Through));
        Assert.Equal([6000, -4000, 29], s.Rows.Select(r => r.Amount));
        Assert.Equal((DateTimeOffset.Parse("2027-01-12T21:31:14+09:00"), "김하늘, \"2주\""), (s.Rows[0].At, s.Rows[0].Payer));
        Assert.True(s.Rows[2].IsInterest);
        Assert.Equal(3, s.Rows.Select(r => r.Id).Distinct().Count());
    }

    [Fact]
    public void A_period_that_ended_earlier_is_complete_only_to_its_end()
    {
        var csv = Csv("2027.01.01", "2027.01.18 06:00:00").Replace("- 2027.01.18", "- 2027.01.10");
        Assert.Equal(DateTimeOffset.Parse("2027-01-11T00:00+09:00"), BankStatement.Parse(csv).Through);
    }

    [Fact]
    public void Refuses_other_files_and_unreadable_rows()
    {
        Assert.Throws<RuleViolationException>(() => BankStatement.Parse("name,amount\na,1"));
        Assert.Throws<RuleViolationException>(() => BankStatement.Parse(Csv("2027.01.01", "2027.01.18 06:00:00", "2027-01-12,입금,6000,6000,일반입금,김하늘")));
        Assert.Throws<RuleViolationException>(() => BankStatement.Parse(Csv("2027.01.01", "2027.01.18 06:00:00", "2027.01.12 21:31:14,입금,육천,6000,일반입금,김하늘")));
    }

    [Theory]
    [InlineData("김하늘", "1")]
    [InlineData("김 하늘", "1")]
    [InlineData("김하늘(2주)", "1")]
    [InlineData("김하늘(5/11주차", "1")]
    [InlineData("김바다", "1")]
    [InlineData("김하늘(마음모아)", "")]
    [InlineData("김하", "")]
    [InlineData("김하늘이", "")]
    [InlineData("박나무", "2,3")]
    [InlineData("", "")]
    public void Finds_who_sent_it(string payer, string expected)
    {
        MemberAccount[] accounts =
        [
            new(new Member("1", "a"), null, true, "김하늘", ["김바다"]), new(new Member("2", "b"), null, true, "박나무", []),
            new(new Member("3", "c"), null, false, "박나무", []), new(new Member("4", "김하늘이"), null, true, null, [])
        ];
        Assert.Equal(expected, string.Join(",", PayerName.FindOwners(payer, accounts).Select(a => a.Id)));
    }
}
