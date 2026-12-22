using Avalonia.Controls;
using Avalonia.Layout;
using HellForge.Core;

namespace HellForge.Launcher;

// MainWindow's Settings > MISSION PICKUPS: a box for each amount a pile can pay, for Forge Credits (four), medals and
// requisition (three each), with how often that amount comes above it. The boxes show the defaults until a value is changed;
// mission-pickups.json keeps only changes.
public partial class MainWindow
{
    static readonly string[] PickupLabels = ["Forge Credits", "Medals", "Requisition"];
    static readonly int[] PickupIncrement = [5, 1, 10];
    readonly NumericUpDown[][] pickupBoxes = [new NumericUpDown[4], new NumericUpDown[3], new NumericUpDown[3]];
    MissionPickupTable pickupTable = new();
    bool updatingPickupsUi;

    string MissionPickupsFile => MissionPickupTable.PathFor(paths.HostRoot);

    void InitializeMissionPickups()
    {
        foreach (var kind in Enum.GetValues<PickupKind>()) AddPickupRow(kind);
        MissionPickupsDefaultButton.Click += (_, _) => ApplyMissionPickupPreset(new MissionPickupTable());
        MissionPickupsAcceleratedButton.Click += (_, _) => ApplyMissionPickupPreset(MissionPickupTable.AcceleratedPickups());
        LoadMissionPickups();
    }

    // Two grid rows per kind: how often each amount comes, then the kind's name and its boxes.
    void AddPickupRow(PickupKind kind)
    {
        MissionPickupsGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        MissionPickupsGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        var row = (int)kind * 2;
        AddPickupCell(new TextBlock { Text = PickupLabels[(int)kind], VerticalAlignment = VerticalAlignment.Center, FontWeight = Avalonia.Media.FontWeight.SemiBold }, row + 1, 0);
        for (var tier = 0; tier < MissionPickupTable.Tiers(kind); tier++)
        {
            var amount = tier;
            AddPickupCell(new TextBlock { Text = MissionPickupTable.Chance(kind, tier) + "% of piles", Classes = { "muted" } }, row, tier + 1);
            var box = new NumericUpDown { Minimum = 0, Increment = PickupIncrement[(int)kind], FormatString = "0", MinWidth = 110, Maximum = MissionPickupTable.Max(kind) };
            box.ValueChanged += (_, _) => PickupChanged(kind, amount);
            pickupBoxes[(int)kind][tier] = box;
            AddPickupCell(box, row + 1, tier + 1);
        }
    }

    // The backend reads the file as the session runs, so the amounts change between sessions only.
    void SetMissionPickupsLocked(bool locked)
    {
        MissionPickupsGrid.IsEnabled = MissionPickupsDefaultButton.IsEnabled = MissionPickupsAcceleratedButton.IsEnabled = !locked;
        MissionPickupsLockedText.IsVisible = locked;
    }

    void AddPickupCell(Control control, int row, int column)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        MissionPickupsGrid.Children.Add(control);
    }

    void LoadMissionPickups()
    {
        pickupTable = MissionPickupTable.Load(MissionPickupsFile, message => Append(message, Red));
        ShowMissionPickups();
    }

    void ShowMissionPickups()
    {
        updatingPickupsUi = true;
        try
        {
            foreach (var kind in Enum.GetValues<PickupKind>())
                for (var tier = 0; tier < MissionPickupTable.Tiers(kind); tier++) pickupBoxes[(int)kind][tier].Value = pickupTable.Amount(kind, tier);
        }
        finally { updatingPickupsUi = false; }
    }

    // Saved on every change. A box left empty goes back to the default, and one holding more than the table keeps (a number
    // over the cap, a fraction) shows what was kept.
    void PickupChanged(PickupKind kind, int tier)
    {
        if (updatingPickupsUi) return;
        var box = pickupBoxes[(int)kind][tier];
        pickupTable.Set(kind, tier, box.Value is { } value ? (int)Math.Min(value, int.MaxValue) : null);
        SaveMissionPickups();
        if (box.Value != pickupTable.Amount(kind, tier)) ShowMissionPickups();
    }

    void ApplyMissionPickupPreset(MissionPickupTable preset)
    {
        pickupTable = preset;
        SaveMissionPickups();
        ShowMissionPickups();
    }

    void SaveMissionPickups()
    {
        try { pickupTable.Save(MissionPickupsFile); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Append("Could not save Mission Pickups: " + error.Message, Red); }
    }
}
