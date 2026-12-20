using EveDealer.Core.Models;
using EveDealer.Desktop.Views;
using Xunit;

namespace EveDealer.Desktop.Tests;

public sealed class BatchScheduleSelectionTests
{
    static CharacterProfileRecord Pilot(long id,string name)=>new(id,name,1,"合成军团",0,0,"[]",30000142,60003760,0);
    static readonly CharacterProfileRecord First=Pilot(41,"合成角色甲");
    static readonly CharacterProfileRecord Second=Pilot(42,"合成角色乙");

    [Fact]
    public void Active_character_is_used_even_when_profile_list_starts_with_another_pilot()
    {
        var chars = new[] { First, Second };
        Assert.Same(Second, BatchView.SelectScheduleCharacter(chars, 42));
        Assert.Same(First, BatchView.SelectScheduleCharacter(chars, 41));
    }

    [Fact]
    public void Missing_active_identity_falls_back_to_first_available_profile()
    {
        var chars = new[] { First, Second };
        Assert.Same(First, BatchView.SelectScheduleCharacter(chars, null));
        Assert.Same(First, BatchView.SelectScheduleCharacter(chars, 999));
        Assert.Null(BatchView.SelectScheduleCharacter([], 42));
    }
}
