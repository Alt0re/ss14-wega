// SPDX-License-Identifier: GPL-3.0-only
using System.Linq;
using Content.Client.Stylesheets;
using Content.Shared.Roleplay;
using Robust.Client.UserInterface;
using Robust.Client.UserInterface.Controls;
using Robust.Shared.Utility;

namespace Content.Client.Roleplay;

/// <summary>Draws a list of <see cref="PanelField"/> as titled inputs with an explanation under each.</summary>
public sealed class CompanionFormControl : BoxContainer
{
    private readonly Dictionary<string, Func<string>> _read = new();
    private readonly Dictionary<string, string> _initial = new();

    public CompanionFormControl()
    {
        Orientation = LayoutOrientation.Vertical;
        HorizontalExpand = true;
        SeparationOverride = 6;
    }

    public bool Dirty => _read.Any(f => f.Value() != _initial[f.Key]);

    public Dictionary<string, string> Values() => _read.ToDictionary(f => f.Key, f => f.Value());

    /// <summary>Only what the user changed, so a stale form cannot overwrite something else.</summary>
    public Dictionary<string, string> Changes() =>
        _read.Where(f => f.Value() != _initial[f.Key]).ToDictionary(f => f.Key, f => f.Value());

    public void Fill(IEnumerable<PanelField> fields)
    {
        RemoveAllChildren();
        _read.Clear();
        _initial.Clear();
        var group = "";
        foreach (var field in fields)
        {
            if (field.Group != group)
            {
                group = field.Group;
                AddChild(new Label { Text = group, StyleClasses = { StyleClass.LabelHeading }, Margin = new Thickness(0, 10, 0, 2) });
            }

            AddField(field);
            _initial[field.Key] = _read[field.Key]();
        }
    }

    private void AddField(PanelField field)
    {
        Control input;
        switch (field.Kind)
        {
            case PanelFieldKind.Bool:
            {
                var box = new CheckBox { Text = field.Title, Pressed = field.Value == "true" };
                _read[field.Key] = () => box.Pressed ? "true" : "false";
                AddChild(box);
                AddChild(Hint(field.Hint));
                return;
            }
            case PanelFieldKind.Choice:
            {
                var options = new OptionButton { MinWidth = 260, HorizontalAlignment = HAlignment.Left };
                for (var i = 0; i < field.Options.Count; i++)
                    options.AddItem(field.Options[i].Title, i);
                options.OnItemSelected += e => options.SelectId(e.Id);
                var index = field.Options.FindIndex(o => o.Id == field.Value);
                if (field.Options.Count > 0)
                    options.SelectId(Math.Max(0, index));
                _read[field.Key] = () => field.Options.Count == 0 ? "" : field.Options[options.SelectedId].Id;
                input = options;
                break;
            }
            case PanelFieldKind.LongText:
            {
                var edit = new TextEdit { TextRope = new Rope.Leaf(field.Value), MinHeight = 90, HorizontalExpand = true };
                _read[field.Key] = () => Rope.Collapse(edit.TextRope);
                input = Framed(edit);
                break;
            }
            default:
            {
                var line = new LineEdit { Text = field.Value, HorizontalExpand = field.Kind != PanelFieldKind.Number };
                if (field.Kind == PanelFieldKind.Number)
                {
                    line.MinWidth = 140;
                    line.HorizontalAlignment = HAlignment.Left;
                }

                _read[field.Key] = () => line.Text;
                input = line;
                break;
            }
        }

        AddChild(new Label { Text = field.Title });
        AddChild(input);
        if (field.Hint.Length > 0)
            AddChild(Hint(field.Hint));
    }

    public static Control Framed(Control control)
    {
        var panel = new PanelContainer { HorizontalExpand = true, StyleClasses = { StyleClass.PanelDark } };
        control.Margin = new Thickness(5);
        panel.AddChild(control);
        return panel;
    }

    /// <summary>Texts come from cards and models, so markup is never interpreted.</summary>
    public static RichTextLabel Hint(string text, bool subtle = true)
    {
        var label = new RichTextLabel { HorizontalExpand = true, Margin = new Thickness(2, 0, 0, 4) };
        SetText(label, text, subtle ? Color.FromHex("#9a9a9a") : null);
        return label;
    }

    public static void SetText(RichTextLabel label, string text, Color? color = null)
    {
        var message = new FormattedMessage();
        if (color != null)
            message.PushColor(color.Value);
        message.AddText(text);
        if (color != null)
            message.Pop();
        label.SetMessage(message);
    }
}
