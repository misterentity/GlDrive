using System;
using System.IO;
using System.Linq;
using System.Xml.Linq;
using Xunit;

namespace GlDrive.Tests;

public sealed class ThemeStyleRegressionTests
{
    [Fact]
    public void Editable_combo_boxes_expose_the_WPF_text_editor()
    {
        var document = XDocument.Load(Path.Combine(FindRepoRoot(), "src", "GlDrive", "App.xaml"));
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";
        XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
        var template = Assert.Single(document.Descendants(presentation + "ControlTemplate"),
            element => (string?)element.Attribute("TargetType") == "ComboBox");
        Assert.Contains(template.Descendants(presentation + "TextBox"),
            editor => (string?)editor.Attribute(xaml + "Name") == "PART_EditableTextBox");
        var editable = Assert.Single(template.Descendants(presentation + "Trigger"),
            trigger => (string?)trigger.Attribute("Property") == "IsEditable"
                && (string?)trigger.Attribute("Value") == "True");
        Assert.Contains(editable.Elements(presentation + "Setter"),
            setter => (string?)setter.Attribute("TargetName") == "PART_EditableTextBox"
                && (string?)setter.Attribute("Property") == "Visibility"
                && (string?)setter.Attribute("Value") == "Visible");
    }

    [Fact]
    public void A_theme_cannot_replace_the_global_ComboBox_template_with_setters_only()
    {
        var root = FindRepoRoot();
        XNamespace presentation = "http://schemas.microsoft.com/winfx/2006/xaml/presentation";

        foreach (var path in Directory.EnumerateFiles(
                     Path.Combine(root, "src", "GlDrive", "UI", "Themes"), "*Theme.xaml"))
        {
            var document = XDocument.Load(path);
            var implicitComboStyles = document
                .Descendants(presentation + "Style")
                .Where(style => (string?)style.Attribute("TargetType") == "ComboBox"
                                && style.Attributes().All(attribute =>
                                    attribute.Name.LocalName is not "Key"));

            foreach (var style in implicitComboStyles)
            {
                Assert.Contains(style.Elements(presentation + "Setter"), setter =>
                    (string?)setter.Attribute("Property") == "Template");
            }
        }
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "src", "GlDrive", "GlDrive.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException("Repository root not found from test output path.");
    }
}
