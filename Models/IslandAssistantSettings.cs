using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace ClassIsland.AISmartClass.Models;

public partial class IslandAssistantSettings : ObservableObject
{
    [ObservableProperty]
    [property: JsonPropertyName("followClassIslandAppearance")]
    private bool _followClassIslandAppearance = true;

    [ObservableProperty]
    [property: JsonPropertyName("fontSize")]
    private double _fontSize = 14;
}
