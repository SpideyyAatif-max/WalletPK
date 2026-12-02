using System.Globalization;
using System.Text;
using System.Text.Json;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Infrastructure.Reports;

/// <summary>
/// A run report as a PDF (M14.D6, QuestPDF): the verdict and every check, the rate and latency over time, the
/// figures per action, where the money went, the Ledger's invariants and what happened during the run. A4, page
/// numbers, Pakistan time.
/// </summary>
internal sealed class RunReportPdf(TimeProvider timeProvider) : IRunReportRenderer
{
    private static readonly TimeSpan Pakistan = TimeSpan.FromHours(5);
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
    private const string Ink = "#1F2937";
    private const string Muted = "#6B7280";
    private const string Accent = "#0F766E";
    private const string Good = "#047857";
    private const string Bad = "#B91C1C";
    private const string Warn = "#B45309";
    private const string Rule = "#E5E7EB";

    /// <summary>The most events listed; a long run's events are cut, oldest kept.</summary>
    public const int MaxEvents = 80;

    static RunReportPdf()
    {
        // Free for individuals and organisations under USD 1M annual revenue (https://www.questpdf.com/license/).
        QuestPDF.Settings.License = LicenseType.Community;
    }

    public byte[] Render(SimulationRun run, ScenarioInfo? scenario)
    {
        ArgumentNullException.ThrowIfNull(run);
        var generatedAt = timeProvider.GetUtcNow();
        return Document.Create(document => document.Page(page =>
        {
            page.Size(PageSizes.A4);
            page.Margin(36);
            page.DefaultTextStyle(style => style.FontSize(9).FontColor(Ink));

            page.Header().Element(header => Header(header, run));
            page.Content().PaddingVertical(12).Column(column =>
            {
                column.Spacing(14);
                column.Item().Element(verdict => Verdict(verdict, run, scenario));
                if (run.Checks.Count > 0)
                {
                    column.Item().Element(section => Section(section, "Checks", content => Checks(content, run.Checks)));
                }

                if (run.Timeline.Count > 1)
                {
                    column.Item().Element(section => Section(section, "Rate and latency", content => content.Column(charts =>
                    {
                        charts.Spacing(6);
                        charts.Item().Height(130).Svg(RateChart(run.Timeline));
                        charts.Item().Height(90).Svg(LatencyChart(run.Timeline));
                        charts.Item().Text("Dashed: the rate asked for. Green: answered per second. Red: failed or throttled. Below: p95 latency per second.")
                            .FontSize(7).FontColor(Muted);
                    })));
                }

                if (run.Actions.Count > 0)
                {
                    column.Item().Element(section => Section(section, "Per action", content => Actions(content, run.Actions)));
                }

                if (run.Flows.Count > 0)
                {
                    column.Item().Element(section => Section(section, "Where the money went", content => Flows(content, run.Flows)));
                }

                if (run.Invariants is { } invariants)
                {
                    column.Item().Element(section => Section(section, "Ledger invariants at the end", content => Invariants(content, invariants)));
                }

                if (run.Events.Count > 0)
                {
                    column.Item().Element(section => Section(section, "What happened", content => Events(content, run)));
                }
            });
            page.Footer().Row(row =>
            {
                row.RelativeItem().Text($"WalletPK Simulation Control Center. Run {run.Id}. Generated {Local(generatedAt):d MMM yyyy, HH:mm:ss} (Pakistan time).")
                    .FontSize(7).FontColor(Muted);
                row.ConstantItem(70).AlignRight().Text(text =>
                {
                    text.DefaultTextStyle(style => style.FontSize(7).FontColor(Muted));
                    text.Span("Page ");
                    text.CurrentPageNumber();
                    text.Span(" of ");
                    text.TotalPages();
                });
            });
        })).GeneratePdf();
    }

    // ---- Sections ----

    private static void Header(IContainer container, SimulationRun run) =>
        container.BorderBottom(1).BorderColor(Accent).PaddingBottom(8).Row(row =>
        {
            row.RelativeItem().Column(column =>
            {
                column.Item().Text("WalletPK").FontSize(18).Bold().FontColor(Accent);
                column.Item().Text("Simulation run report").FontSize(11).FontColor(Muted);
            });
            row.RelativeItem(2).AlignRight().Column(column =>
            {
                column.Item().AlignRight().Text(run.Scenario == "traffic" ? run.Title : $"{run.Scenario} · {run.Title}").FontSize(13).Bold();
                column.Item().AlignRight().Text($"Started {Local(run.StartedAt):d MMM yyyy, HH:mm:ss} by {run.StartedBy}").FontColor(Muted);
                column.Item().AlignRight().Text(run.FinishedAt is { } finished
                    ? $"Took {Duration(finished - run.StartedAt)}"
                    : "Still running when this was made").FontColor(Muted);
            });
        });

    private static void Verdict(IContainer container, SimulationRun run, ScenarioInfo? scenario)
    {
        var (label, colour, background) = run.Status switch
        {
            RunStatuses.Passed => ("Passed", Good, "#ECFDF5"),
            RunStatuses.Failed => ("Failed", Bad, "#FEF2F2"),
            RunStatuses.Error => ("Could not finish", Bad, "#FEF2F2"),
            RunStatuses.Cancelled => ("Cancelled", Warn, "#FFFBEB"),
            RunStatuses.Completed => ("Completed", Accent, "#F0FDFA"),
            _ => ("Running", Accent, "#F0FDFA"),
        };
        container.Background(background).Padding(10).Column(column =>
        {
            column.Spacing(4);
            column.Item().Row(row =>
            {
                row.RelativeItem().Text(label).FontSize(16).Bold().FontColor(colour);
                if (run.Checks.Count > 0)
                {
                    row.RelativeItem().AlignRight().Text($"{run.Checks.Count(check => check.Passed)} of {run.Checks.Count} checks held").FontSize(11).SemiBold();
                }
            });
            if (scenario is not null)
            {
                column.Item().Text(scenario.Description).FontColor(Muted);
                column.Item().Text(text =>
                {
                    text.Span("To pass: ").SemiBold();
                    text.Span(scenario.Pass);
                });
            }

            if (run.Parameters.Count > 0)
            {
                column.Item().Text(text =>
                {
                    text.Span("Parameters: ").SemiBold();
                    text.Span(string.Join(", ", run.Parameters.Select(pair => $"{Describe(scenario, pair.Key)} {Number(pair.Value)}")));
                });
            }

            if (!string.IsNullOrWhiteSpace(run.Error))
            {
                column.Item().Text(run.Error).FontColor(Bad);
            }
        });
    }

    private static void Section(IContainer container, string title, Action<IContainer> content) =>
        container.Column(column =>
        {
            column.Item().PaddingBottom(4).Text(title).FontSize(11).Bold().FontColor(Accent);
            column.Item().Element(content);
        });

    private static void Checks(IContainer container, IReadOnlyList<Check> checks) =>
        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.ConstantColumn(34);
                columns.RelativeColumn(4);
                columns.RelativeColumn(3);
                columns.RelativeColumn(3);
            });
            HeaderRow(table, "", "Check", "Expected", "Actual");
            foreach (var check in checks)
            {
                Cell(table).Text(check.Passed ? "Pass" : "Fail").Bold().FontColor(check.Passed ? Good : Bad);
                Cell(table).Text(check.Name);
                Cell(table).Text(check.Expected).FontColor(Muted);
                Cell(table).Text(check.Actual);
            }
        });

    private static void Actions(IContainer container, IReadOnlyList<ActionSummary> actions) =>
        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn(3);
                for (var index = 0; index < 9; index++)
                {
                    columns.RelativeColumn();
                }
            });
            HeaderRow(table, "Action", "Total", "Accepted", "Declined", "Throttled", "Failed", "Skipped", "p50 ms", "p95 ms", "p99 ms");
            foreach (var action in actions)
            {
                Cell(table).Text(action.Action);
                NumberCell(table, action.Total);
                NumberCell(table, action.Succeeded);
                NumberCell(table, action.Declined);
                NumberCell(table, action.Throttled);
                Cell(table).AlignRight().Text(action.Failed.ToString("N0", Invariant)).FontColor(action.Failed > 0 ? Bad : Ink);
                NumberCell(table, action.Skipped);
                NumberCell(table, action.P50Ms);
                NumberCell(table, action.P95Ms);
                NumberCell(table, action.P99Ms);
            }
        });

    private static void Flows(IContainer container, IReadOnlyList<CityFlow> flows)
    {
        var total = flows.Sum(flow => flow.AmountPaisa);
        container.Table(table =>
        {
            table.ColumnsDefinition(columns =>
            {
                columns.RelativeColumn(4);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
                columns.RelativeColumn(2);
            });
            HeaderRow(table, "From → to", "Payments", "Amount", "Share");
            foreach (var flow in flows.Take(15))
            {
                Cell(table).Text(flow.From == flow.To ? $"Within {flow.From}" : $"{flow.From} → {flow.To}");
                NumberCell(table, flow.Count);
                Cell(table).AlignRight().Text(Rupees(flow.AmountPaisa));
                Cell(table).AlignRight().Text(total == 0 ? "—" : (flow.AmountPaisa / (double)total).ToString("P1", Invariant));
            }
        });
    }

    private static void Invariants(IContainer container, JsonElement report)
    {
        var healthy = Property(report, "healthy") is { ValueKind: JsonValueKind.True };
        var checks = Property(report, "checks") is { ValueKind: JsonValueKind.Array } array ? array.EnumerateArray().ToList() : [];
        container.Column(column =>
        {
            column.Spacing(4);
            column.Item().Text(healthy ? "The books balance: every invariant held." : "An invariant was broken.").SemiBold().FontColor(healthy ? Good : Bad);
            column.Item().Table(table =>
            {
                table.ColumnsDefinition(columns =>
                {
                    columns.ConstantColumn(34);
                    columns.RelativeColumn(3);
                    columns.RelativeColumn(5);
                });
                HeaderRow(table, "", "Invariant", "Detail");
                foreach (var check in checks)
                {
                    var passed = Property(check, "passed") is { ValueKind: JsonValueKind.True };
                    Cell(table).Text(passed ? "Pass" : "Fail").Bold().FontColor(passed ? Good : Bad);
                    Cell(table).Text(Property(check, "description")?.GetString() ?? Property(check, "name")?.GetString() ?? "");
                    Cell(table).Text(Property(check, "detail")?.GetString() ?? "").FontColor(Muted);
                }
            });
        });
    }

    private static void Events(IContainer container, SimulationRun run) =>
        container.Column(column =>
        {
            column.Spacing(2);
            foreach (var runEvent in run.Events.Take(MaxEvents))
            {
                column.Item().Row(row =>
                {
                    row.ConstantItem(44).Text($"+{Duration(runEvent.At - run.StartedAt, compact: true)}").FontColor(Muted);
                    row.ConstantItem(52).Text(runEvent.Kind).FontColor(runEvent.Kind switch
                    {
                        "chaos" => Warn,
                        "warning" => Bad,
                        _ => Muted,
                    });
                    row.RelativeItem().Text(runEvent.Text);
                });
            }

            if (run.Events.Count > MaxEvents)
            {
                column.Item().Text($"… and {(run.Events.Count - MaxEvents).ToString("N0", Invariant)} more, in the Control Center.").FontColor(Muted).Italic();
            }
        });

    // ---- Charts (SVG, drawn here so the PDF needs nothing else) ----

    /// <summary>Requested rate (dashed), answered per second (green) and failures (red bars).</summary>
    internal static string RateChart(IReadOnlyList<TimelinePoint> timeline)
    {
        var answered = timeline.Select(point => (double)(point.Succeeded + point.Declined)).ToList();
        var target = timeline.Select(point => point.TargetTps).ToList();
        var failed = timeline.Select(point => (double)point.Failed).ToList();
        var top = NiceMax(answered.Concat(target).Concat(failed).DefaultIfEmpty(1).Max());
        var chart = new SvgChart(520, 130, top, timeline.Count, "per second");
        chart.Bars(failed, Bad);
        chart.Line(answered, Good, dashed: false);
        chart.Line(target, Muted, dashed: true);
        chart.XAxis(timeline[0].Second, timeline[^1].Second);
        return chart.ToString();
    }

    /// <summary>The p95 latency of each second.</summary>
    internal static string LatencyChart(IReadOnlyList<TimelinePoint> timeline)
    {
        var p95 = timeline.Select(point => point.P95Ms).ToList();
        var chart = new SvgChart(520, 90, NiceMax(p95.DefaultIfEmpty(1).Max()), timeline.Count, "p95 ms");
        chart.Line(p95, Accent, dashed: false);
        chart.XAxis(timeline[0].Second, timeline[^1].Second);
        return chart.ToString();
    }

    private static double NiceMax(double value)
    {
        if (value <= 0)
        {
            return 1;
        }

        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var step in new[] { 1, 2, 2.5, 5, 10 })
        {
            if (value <= step * magnitude)
            {
                return step * magnitude;
            }
        }

        return 10 * magnitude;
    }

    /// <summary>A small line and bar chart with a y axis from 0 to a top value.</summary>
    private sealed class SvgChart
    {
        private const double Left = 44;
        private const double Bottom = 16;
        private const double TopPad = 6;
        private readonly double _width;
        private readonly double _height;
        private readonly double _top;
        private readonly int _count;
        private readonly StringBuilder _svg = new();

        public SvgChart(double width, double height, double top, int count, string unit)
        {
            _width = width;
            _height = height;
            _top = top;
            _count = Math.Max(count, 2);
            _svg.Append(Invariant, $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {height}\" width=\"{width}\" height=\"{height}\">");
            for (var tick = 0; tick <= 4; tick++)
            {
                var value = top * tick / 4;
                var y = Y(value);
                _svg.Append(Invariant, $"<line x1=\"{Left}\" y1=\"{y:0.#}\" x2=\"{width}\" y2=\"{y:0.#}\" stroke=\"{Rule}\" stroke-width=\"0.6\"/>");
                _svg.Append(Invariant, $"<text x=\"{Left - 4}\" y=\"{y + 3:0.#}\" font-size=\"7\" fill=\"{Muted}\" text-anchor=\"end\">{Escape(Number(value))}</text>");
            }

            _svg.Append(Invariant, $"<text x=\"{Left}\" y=\"{TopPad - 1}\" font-size=\"7\" fill=\"{Muted}\">{Escape(unit)}</text>");
        }

        private double PlotWidth => _width - Left - 4;

        private double X(int index) => Left + (PlotWidth * index / (_count - 1));

        private double Y(double value) => TopPad + ((_height - Bottom - TopPad) * (1 - Math.Clamp(value / _top, 0, 1)));

        public void Line(IReadOnlyList<double> values, string colour, bool dashed)
        {
            if (values.Count == 0)
            {
                return;
            }

            var points = string.Join(' ', values.Select((value, index) => string.Create(Invariant, $"{X(index):0.#},{Y(value):0.#}")));
            var dash = dashed ? " stroke-dasharray=\"4 3\"" : "";
            _svg.Append(Invariant, $"<polyline points=\"{points}\" fill=\"none\" stroke=\"{colour}\" stroke-width=\"1.2\" stroke-linejoin=\"round\"{dash}/>");
        }

        public void Bars(IReadOnlyList<double> values, string colour)
        {
            var width = Math.Max(PlotWidth / _count * 0.8, 0.6);
            for (var index = 0; index < values.Count; index++)
            {
                if (values[index] <= 0)
                {
                    continue;
                }

                var y = Y(values[index]);
                _svg.Append(Invariant, $"<rect x=\"{X(index) - (width / 2):0.##}\" y=\"{y:0.#}\" width=\"{width:0.##}\" height=\"{Y(0) - y:0.#}\" fill=\"{colour}\" fill-opacity=\"0.55\"/>");
            }
        }

        public void XAxis(int firstSecond, int lastSecond)
        {
            var y = _height - 4;
            _svg.Append(Invariant, $"<text x=\"{Left}\" y=\"{y}\" font-size=\"7\" fill=\"{Muted}\">{Escape(Clock(firstSecond))}</text>");
            _svg.Append(Invariant, $"<text x=\"{_width - 4}\" y=\"{y}\" font-size=\"7\" fill=\"{Muted}\" text-anchor=\"end\">{Escape(Clock(lastSecond))}</text>");
        }

        public override string ToString() => _svg + "</svg>";

        private static string Clock(int second) => $"{second / 60}:{second % 60:00}";

        private static string Escape(string text) => text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);
    }

    // ---- Helpers ----

    private static void HeaderRow(TableDescriptor table, params string[] titles)
    {
        foreach (var title in titles)
        {
            table.Cell().BorderBottom(1).BorderColor(Accent).PaddingVertical(3).PaddingHorizontal(2)
                .Text(title).FontSize(8).SemiBold().FontColor(Muted);
        }
    }

    private static IContainer Cell(TableDescriptor table) =>
        table.Cell().BorderBottom(0.5f).BorderColor(Rule).PaddingVertical(3).PaddingHorizontal(2);

    private static void NumberCell(TableDescriptor table, double value) => Cell(table).AlignRight().Text(Number(value));

    private static JsonElement? Property(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return property.Value;
            }
        }

        return null;
    }

    private static string Describe(ScenarioInfo? scenario, string name) =>
        scenario?.Parameters.FirstOrDefault(parameter => string.Equals(parameter.Name, name, StringComparison.OrdinalIgnoreCase))?.Description ?? name;

    private static string Number(double value) =>
        value == Math.Floor(value) ? value.ToString("N0", Invariant) : value.ToString("N1", Invariant);

    private static string Rupees(long paisa) => "Rs. " + (paisa / 100m).ToString("N2", Invariant);

    private static DateTimeOffset Local(DateTimeOffset at) => at.ToOffset(Pakistan);

    private static string Duration(TimeSpan span, bool compact = false)
    {
        if (span < TimeSpan.Zero)
        {
            span = TimeSpan.Zero;
        }

        if (compact)
        {
            return $"{(int)span.TotalMinutes}:{span.Seconds:00}";
        }

        return span.TotalMinutes >= 1
            ? $"{(int)span.TotalMinutes} min {span.Seconds} s"
            : $"{span.TotalSeconds.ToString("0.#", Invariant)} s";
    }
}
