using Autodesk.AutoCAD.DatabaseServices;
using AcColor = Autodesk.AutoCAD.Colors.Color;

namespace Plant3DtoHTML.Plugin.Extraction;

public static class ColorAndLayerResolver
{
    public static bool IsEntityAndLayerVisible(Entity ent, Transaction tr, Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)> layerCache)
    {
        if (!ent.Visible) return false;
        var layerInfo = GetLayerInfo(ent.LayerId, tr, layerCache);
        return layerInfo.IsVisible;
    }

    public static (string LayerName, uint ColorRgb) ResolveLayerAndColor(
        Entity ent,
        uint parentBlockColorRgb,
        Transaction tr,
        Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)> layerCache)
    {
        var layerInfo = GetLayerInfo(ent.LayerId, tr, layerCache);
        string layerName = !string.IsNullOrEmpty(layerInfo.Name) ? layerInfo.Name : (ent.Layer ?? "0");

        AcColor c = ent.Color;
        if (c == null || c.IsByLayer)
        {
            return (layerName, layerInfo.ColorRgb);
        }
        if (c.IsByBlock)
        {
            return (layerName, parentBlockColorRgb != 0 ? parentBlockColorRgb : layerInfo.ColorRgb);
        }
        return (layerName, AcColorToRgb(c, layerInfo.ColorRgb));
    }

    private static (bool IsVisible, uint ColorRgb, string Name) GetLayerInfo(
        ObjectId layerId,
        Transaction tr,
        Dictionary<ObjectId, (bool IsVisible, uint ColorRgb, string Name)> cache)
    {
        if (layerId.IsNull || !layerId.IsValid)
            return (true, 0x8CA2B8u, "0");

        if (cache.TryGetValue(layerId, out var cached))
            return cached;

        try
        {
            if (tr.GetObject(layerId, OpenMode.ForRead) is LayerTableRecord ltr)
            {
                bool isVis = !ltr.IsOff && !ltr.IsFrozen;
                uint rgb = AcColorToRgb(ltr.Color, 0x8CA2B8u);
                var info = (isVis, rgb, ltr.Name ?? "0");
                cache[layerId] = info;
                return info;
            }
        }
        catch
        {
            // Fallback on locked/erased layer
        }

        var fallback = (true, 0x8CA2B8u, "0");
        cache[layerId] = fallback;
        return fallback;
    }

    public static uint AcColorToRgb(AcColor? color, uint defaultRgb = 0x8CA2B8u)
    {
        if (color == null) return defaultRgb;
        try
        {
            var rgb = color.ColorValue;
            uint r = rgb.R;
            uint g = rgb.G;
            uint b = rgb.B;
            // Avoid pure black (from index 7 on white background) so 3D parts stay visible
            if (r < 18 && g < 18 && b < 18)
                return 0xD0D8E2u;
            return (r << 16) | (g << 8) | b;
        }
        catch
        {
            return defaultRgb;
        }
    }
}
