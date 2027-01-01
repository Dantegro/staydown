using System.Windows;
using System.Windows.Media;

namespace StayDown
{
    public static class Look
    {
        public static Color C(string hex) { return (Color)ColorConverter.ConvertFromString(hex); }

        public static void Theme(bool night)
        {
            ResourceDictionary r = Application.Current.Resources;
            Set(r, "Scene", night ? "#1D2B47" : "#D6E8F2");
            Set(r, "Page", night ? "#1D2B47" : "#FBFCFD");
            Set(r, "Ink", night ? "#F2F6FB" : "#22304D");
            Set(r, "Muted", night ? "#A9B8D0" : "#5A6982");
            Set(r, "Fill", night ? "#2B3B5C" : "#EAF1F6");
            Set(r, "FillHover", night ? "#364A70" : "#DCE8F0");
            Set(r, "Shelf", night ? "#4A5E88" : "#22304D");
            Set(r, "GoFill", night ? "#FFCF5C" : "#22304D");
            Set(r, "GoText", night ? "#22304D" : "#FFFFFF");
            Set(r, "Warn", night ? "#FFB39F" : "#B23A1E");
        }

        static void Set(ResourceDictionary r, string key, string hex)
        {
            SolidColorBrush b = new SolidColorBrush(C(hex)); b.Freeze(); r[key] = b;
        }

        public const string Styles = @"
<ResourceDictionary xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'>
  <Style x:Key='Ring'><Setter Property='Control.Template'><Setter.Value><ControlTemplate>
    <Rectangle Margin='-3' RadiusX='12' RadiusY='12' Stroke='#F58A72' StrokeThickness='2'/></ControlTemplate></Setter.Value></Setter></Style>

  <Style x:Key='Base' TargetType='ButtonBase'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='Background' Value='Transparent'/>
    <Setter Property='Padding' Value='14,9'/><Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ButtonBase'>
      <Border x:Name='b' Background='{TemplateBinding Background}' CornerRadius='10' Padding='{TemplateBinding Padding}'>
        <ContentPresenter HorizontalAlignment='{TemplateBinding HorizontalContentAlignment}' VerticalAlignment='Center'/></Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.86'/></Trigger>
        <Trigger Property='IsEnabled' Value='False'><Setter TargetName='b' Property='Opacity' Value='0.45'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>
  <Style x:Key='Go' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource GoFill}'/><Setter Property='Foreground' Value='{DynamicResource GoText}'/>
    <Setter Property='Padding' Value='18,13'/><Setter Property='FontSize' Value='15'/></Style>
  <Style x:Key='Soft' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource Fill}'/></Style>
  <Style x:Key='Link' TargetType='ButtonBase' BasedOn='{StaticResource Base}'>
    <Setter Property='Foreground' Value='{DynamicResource Muted}'/><Setter Property='Padding' Value='8,6'/></Style>

  <Style x:Key='Block' TargetType='ButtonBase'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Foreground' Value='#22304D'/><Setter Property='BorderBrush' Value='Transparent'/><Setter Property='FontWeight' Value='SemiBold'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ButtonBase'>
      <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='2' CornerRadius='5' Padding='2,0'>
        <ContentPresenter VerticalAlignment='Top'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Opacity' Value='0.86'/></Trigger></ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter></Style>

  <Style x:Key='Row' TargetType='RadioButton'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='Margin' Value='0,0,0,4'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='RadioButton'>
      <Border x:Name='b' Background='Transparent' CornerRadius='12' Padding='14,10'><Grid>
        <Grid.ColumnDefinitions><ColumnDefinition Width='30'/><ColumnDefinition/></Grid.ColumnDefinitions>
        <Ellipse x:Name='o' Width='18' Height='18' HorizontalAlignment='Left' Stroke='{DynamicResource Muted}' StrokeThickness='2'/>
        <Ellipse x:Name='i' Width='18' Height='18' HorizontalAlignment='Left' Fill='#FFCF5C' Stroke='{DynamicResource Ink}' StrokeThickness='2' Visibility='Hidden'/>
        <ContentPresenter Grid.Column='1' VerticalAlignment='Center'/></Grid></Border>
      <ControlTemplate.Triggers>
        <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='b' Property='Background' Value='{DynamicResource Fill}'/></Trigger>
        <Trigger Property='IsChecked' Value='True'><Setter TargetName='b' Property='Background' Value='{DynamicResource Fill}'/><Setter TargetName='i' Property='Visibility' Value='Visible'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style x:Key='Pick' TargetType='ToggleButton' BasedOn='{StaticResource Base}'>
    <Setter Property='Background' Value='{DynamicResource Page}'/><Setter Property='Padding' Value='9,6'/><Setter Property='Margin' Value='0,0,5,5'/>
    <Style.Triggers><Trigger Property='IsChecked' Value='True'>
      <Setter Property='Background' Value='#FFCF5C'/><Setter Property='Foreground' Value='#22304D'/></Trigger></Style.Triggers></Style>

  <Style x:Key='Switch' TargetType='ToggleButton'>
    <Setter Property='Cursor' Value='Hand'/><Setter Property='FocusVisualStyle' Value='{StaticResource Ring}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ToggleButton'>
      <Border x:Name='t' Width='46' Height='26' CornerRadius='13' Background='{DynamicResource Muted}'>
        <Ellipse x:Name='k' Width='20' Height='20' Fill='White' HorizontalAlignment='Left' Margin='3,0'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsChecked' Value='True'>
        <Setter TargetName='t' Property='Background' Value='#2E8F6E'/><Setter TargetName='k' Property='HorizontalAlignment' Value='Right'/></Trigger>
      </ControlTemplate.Triggers></ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='TextBox'>
    <Setter Property='Foreground' Value='{DynamicResource Ink}'/><Setter Property='CaretBrush' Value='{DynamicResource Ink}'/>
    <Setter Property='Background' Value='{DynamicResource Fill}'/><Setter Property='Padding' Value='10,9'/><Setter Property='BorderBrush' Value='{DynamicResource Fill}'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='TextBox'>
      <Border x:Name='b' Background='{TemplateBinding Background}' BorderBrush='{TemplateBinding BorderBrush}' BorderThickness='2' CornerRadius='10'>
        <ScrollViewer x:Name='PART_ContentHost' HorizontalScrollBarVisibility='Hidden' VerticalScrollBarVisibility='Hidden'/></Border>
      <ControlTemplate.Triggers><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='b' Property='BorderBrush' Value='#F58A72'/></Trigger></ControlTemplate.Triggers>
    </ControlTemplate></Setter.Value></Setter>
  </Style>

  <Style TargetType='ScrollBar'>
    <Setter Property='Width' Value='8'/><Setter Property='MinWidth' Value='8'/>
    <Setter Property='Template'><Setter.Value><ControlTemplate TargetType='ScrollBar'>
      <Track x:Name='PART_Track' IsDirectionReversed='True'><Track.Thumb><Thumb><Thumb.Template><ControlTemplate TargetType='Thumb'>
        <Border CornerRadius='4' Background='{DynamicResource Muted}' Opacity='0.5'/></ControlTemplate></Thumb.Template></Thumb></Track.Thumb></Track>
    </ControlTemplate></Setter.Value></Setter>
  </Style>
</ResourceDictionary>";
    }
}
