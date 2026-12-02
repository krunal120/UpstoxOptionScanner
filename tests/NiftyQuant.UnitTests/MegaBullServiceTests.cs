using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NiftyQuant.Application.Common.Options;
using NiftyQuant.Infrastructure.Services;
using Xunit;

namespace NiftyQuant.UnitTests;

public class MegaBullServiceTests
{
    private static MegaBullService CreateService()
    {
        return new MegaBullService(
            new HttpClient(),
            Options.Create(new MegaBullOptions { IsEnabled = true, ApiKey = "test-key" }),
            NullLogger<MegaBullService>.Instance);
    }

    [Fact]
    public void ResolveInstrumentToken_ResolvesDecemberContractsAcrossNiftyBankNiftyAndSensex()
    {
        var service = CreateService();
        const string csv = """
            "NIFTY26D0825900CE","NIFTY 08 DEC 25900 CE","10946050"
            "BANKNIFTY26DEC64000PE","BANKNIFTY 29 DEC 64000 PE","15348738"
            "SENSEX26D0383500PE","SENSEX 03 DEC 83500 PE","210989061"
            """;

        service.LoadInstrumentsFromCsv(csv);

        service.ResolveInstrumentToken("NIFTY 08 DEC 25900 CE", "CE", 25900m, new DateTime(2026, 12, 8))
            .Should().Be("10946050");

        service.ResolveInstrumentToken("BANKNIFTY 29 DEC 64000 PE", "PE", 64000m, new DateTime(2026, 12, 29))
            .Should().Be("15348738");

        service.ResolveInstrumentToken("SENSEX 03 DEC 83500 PE", "PE", 83500m, new DateTime(2026, 12, 3))
            .Should().Be("210989061");
    }
}
