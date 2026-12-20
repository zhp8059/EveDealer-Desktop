using EveDealer.Core.Services;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class ShoppingTrialExportTests
{
    [Fact]
    public void Trial_multibuy_lines_include_only_positive_net_shortages_in_material_order()
    {
        var rows=new[]
        {
            new ShoppingMaterial(34,"三钛合金",100,40,20,5),
            new ShoppingMaterial(35,"类晶体胶矿",50,50,0,0),
            new ShoppingMaterial(36,"同位素",12345,0,0,345)
        };
        Assert.Equal(["三钛合金 35","同位素 12000"],BatchView.BuildTrialMultibuyLines(rows));
    }

    [Fact]
    public void Fully_covered_or_empty_requirements_produce_no_multibuy_text()
    {
        Assert.Empty(BatchView.BuildTrialMultibuyLines([]));
        Assert.Empty(BatchView.BuildTrialMultibuyLines([new ShoppingMaterial(34,"三钛合金",10,5,5,0)]));
    }
}
