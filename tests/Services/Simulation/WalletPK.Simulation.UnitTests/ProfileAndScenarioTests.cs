using System.Globalization;
using System.Numerics;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.UnitTests;

/// <summary>M13.2 profiles, M13.5 scenario parameters, and the test data the users send.</summary>
public sealed class ProfileAndScenarioTests
{
    [Fact]
    public void There_are_the_five_profiles_of_the_proposal() =>
        Profiles.All.Select(profile => profile.Name).ShouldBe(["student", "salaried", "shopkeeper", "agent", "fraudster"]);

    [Fact]
    public void Every_profile_moves_sensible_amounts()
    {
        foreach (var profile in Profiles.All)
        {
            profile.MinAmountPaisa.ShouldBeGreaterThan(0);
            profile.MaxAmountPaisa.ShouldBeGreaterThanOrEqualTo(profile.MinAmountPaisa);
            profile.Actions.Values.Sum().ShouldBeGreaterThan(0);
        }
    }

    [Theory]
    [InlineData(200, 70, 90, 24, 16)]
    [InlineData(10, 3, 5, 1, 1)]
    [InlineData(3, 1, 1, 1, 0)]
    public void A_mix_is_shared_out_in_whole_users(int users, int students, int salaried, int shopkeepers, int agents)
    {
        var counts = Profiles.Allocate(Profiles.DefaultMix, users);

        counts.Values.Sum().ShouldBe(users);
        counts.GetValueOrDefault("student").ShouldBe(students);
        counts.GetValueOrDefault("salaried").ShouldBe(salaried);
        counts.GetValueOrDefault("shopkeeper").ShouldBe(shopkeepers);
        counts.GetValueOrDefault("agent").ShouldBe(agents);
        counts.ContainsKey("fraudster").ShouldBeFalse();
    }

    [Fact]
    public void The_weighted_picker_follows_the_weights()
    {
        var picker = new WeightedPicker<string>([new("a", 1), new("b", 3), new("never", 0)]);
        var random = new Random(7);
        var counts = Enumerable.Range(0, 40_000).Select(_ => picker.Pick(random.NextDouble())).GroupBy(pick => pick).ToDictionary(group => group.Key, group => group.Count());

        counts.ContainsKey("never").ShouldBeFalse();
        ((double)counts["b"] / counts["a"]).ShouldBe(3, 0.15);
        picker.Pick(0).ShouldBe("a");
        picker.Pick(0.999999).ShouldBe("b");
    }

    [Fact]
    public void Agents_only_take_cash_and_check_their_balance()
    {
        var agent = new VirtualUser { Profile = Profiles.Agent, AgentId = Guid.NewGuid() };
        var student = new VirtualUser { Profile = Profiles.Student };

        ActionRunner.CanDo(agent, ActionKind.CashIn).ShouldBeTrue();
        ActionRunner.CanDo(agent, ActionKind.P2PTransfer).ShouldBeFalse();
        ActionRunner.CanDo(agent, ActionKind.CheckBalance).ShouldBeTrue();
        ActionRunner.CanDo(student, ActionKind.CashIn).ShouldBeFalse();
        ActionRunner.CanDo(student, ActionKind.BillPayment).ShouldBeTrue();
    }

    [Fact]
    public void People_pay_the_same_few_contacts_but_a_fraudster_pays_anyone()
    {
        var people = Enumerable.Range(0, 50).Select(_ => new VirtualUser { Id = Guid.NewGuid(), Profile = Profiles.Salaried }).ToList();
        var sender = people[0];
        var random = new Random(3);

        Enumerable.Range(0, 200).Select(_ => ActionRunner.Recipient(sender, people, random, anyone: false)!.Id).Distinct().Count().ShouldBeLessThanOrEqualTo(3);
        Enumerable.Range(0, 200).Select(_ => ActionRunner.Recipient(sender, people, random, anyone: true)!.Id).Distinct().Count().ShouldBeGreaterThan(20);
        Enumerable.Range(0, 200).ShouldAllBe(_ => ActionRunner.Recipient(sender, people, random, anyone: false)!.Id != sender.Id);
    }

    [Fact]
    public void The_scenarios_are_the_demo_data_and_S1_to_S8_with_S6b_and_only_S7_needs_container_control()
    {
        ScenarioCatalogue.All.Select(scenario => scenario.Id).ShouldBe(["DEMO", "S1", "S2", "S3", "S4", "S5", "S6", "S6b", "S7", "S8"]);
        ScenarioCatalogue.All.Where(scenario => scenario.NeedsContainerControl).Select(scenario => scenario.Id).ShouldBe(["S7"]);
        ScenarioCatalogue.All.ShouldAllBe(scenario => scenario.Parameters.All(parameter => parameter.Default >= parameter.Min && parameter.Default <= parameter.Max));
    }

    [Fact]
    public void Scenario_parameters_take_defaults_and_refuse_unknown_or_out_of_range_values()
    {
        var (values, problem) = ScenarioCatalogue.S1.Resolve(new Dictionary<string, double> { ["TPS"] = 120 });
        problem.ShouldBeNull();
        values!["tps"].ShouldBe(120);
        values["users"].ShouldBe(200);

        ScenarioCatalogue.S1.Resolve(new Dictionary<string, double> { ["speed"] = 1 }).Problem.ShouldNotBeNull().ShouldContain("no parameter");
        ScenarioCatalogue.S4.Resolve(new Dictionary<string, double> { ["attempts"] = 10_000 }).Problem.ShouldNotBeNull().ShouldContain("attempts");
    }

    [Fact]
    public void Checks_say_what_was_expected_and_what_was_measured()
    {
        Check.AtMost("p95", 120.5, 150, " ms").ShouldBe(new Check("p95", "≤ 150 ms", "120.5 ms", true));
        Check.AtLeast("rate", 40, 45, "/s").Passed.ShouldBeFalse();
        Check.Equal("debits", 1, 1).Passed.ShouldBeTrue();
    }

    [Fact]
    public void IBANs_have_valid_check_digits_and_are_never_closed_or_blocked()
    {
        var random = new Random(11);
        foreach (var bank in TestData.Banks.Keys)
        {
            for (var index = 0; index < 50; index++)
            {
                var iban = TestData.Iban(random, bank);
                iban.Length.ShouldBe(24);
                iban.ShouldStartWith("PK");
                iban[4..8].ShouldBe(TestData.Banks[bank]);
                iban.ShouldNotEndWith("0000");
                iban.ShouldNotEndWith("9999");
                Mod97(iban).ShouldBe(1);
            }
        }
    }

    [Fact]
    public void Test_values_avoid_the_providers_special_cases()
    {
        var random = new Random(5);
        for (var index = 0; index < 500; index++)
        {
            TestData.Mobile(random).ShouldNotEndWith("000");
            TestData.Mobile(random, "JAZZ").ShouldStartWith("+923");
            TestData.Cnic(random).Length.ShouldBe(13);
            TestData.Cnic(random)[..5].ShouldNotBeOneOf("70000", "71111", "72222");
            var consumer = TestData.ConsumerNumber(random, "KE");
            consumer.Length.ShouldBe(13);
            consumer[^4..].ShouldNotBeOneOf("0000", "1111", "2222");
            (TestData.Amount(random, 5_000, 150_000) % 100).ShouldBe(0);
        }

        TestData.Local("+923001234567").ShouldBe("03001234567");
    }

    private static int Mod97(string iban)
    {
        var rearranged = iban[4..] + iban[..4];
        var digits = string.Concat(rearranged.Select(character => char.IsAsciiDigit(character) ? character.ToString() : (character - 'A' + 10).ToString(CultureInfo.InvariantCulture)));
        return (int)(BigInteger.Parse(digits, CultureInfo.InvariantCulture) % 97);
    }
}
