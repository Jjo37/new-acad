using System.Collections;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.Civil.ApplicationServices;
using Autodesk.Civil.DatabaseServices;

namespace Civil3DMcpPlugin;

public static class LookupUtils
{
  public static ObjectId GetLayerId(Database database, Transaction transaction, string? layerName)
  {
    return GetLayerId(database, transaction, layerName, strict: false);
  }

  // 2026-08-12 M3: strict 模式——名称明确给定但图层不存在时抛错(不静默回退到当前图层, 防画错地方)
  public static ObjectId GetLayerId(Database database, Transaction transaction, string? layerName, bool strict)
  {
    if (string.IsNullOrWhiteSpace(layerName))
    {
      return database.Clayer;
    }

    var layerTable = CivilObjectUtils.GetRequiredObject<LayerTable>(transaction, database.LayerTableId, OpenMode.ForRead);
    if (layerTable.Has(layerName))
    {
      return layerTable[layerName];
    }

    if (strict)
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", Loc.Tk("error.layerNotFound", ("name", layerName)));
    }
    return database.Clayer;
  }

  // 2026-08-12: 线型名 → ObjectId（不存在返回 Null=ByLayer；ByLayer/ByBlock 直接返 Null）
  public static ObjectId GetLinetypeId(Database database, Transaction transaction, string? linetypeName)
  {
    if (string.IsNullOrWhiteSpace(linetypeName)) return ObjectId.Null;
    var name = linetypeName.Trim();
    if (name.Equals("ByLayer", StringComparison.OrdinalIgnoreCase) || name.Equals("ByBlock", StringComparison.OrdinalIgnoreCase))
      return ObjectId.Null;
    var linetypeTable = CivilObjectUtils.GetRequiredObject<LinetypeTable>(transaction, database.LinetypeTableId, OpenMode.ForRead);
    if (linetypeTable.Has(name)) return linetypeTable[name];
    return ObjectId.Null;
  }

  public static ObjectId GetSiteId(CivilDocument civilDoc, Transaction transaction, string? siteName)
  {
    if (string.IsNullOrWhiteSpace(siteName))
    {
      return ObjectId.Null;
    }

    foreach (ObjectId objectId in civilDoc.GetSiteIds())
    {
      var site = CivilObjectUtils.GetRequiredObject<Site>(transaction, objectId, OpenMode.ForRead);
      if (string.Equals(site.Name, siteName, StringComparison.OrdinalIgnoreCase))
      {
        return objectId;
      }
    }

    return ObjectId.Null;
  }

  public static ObjectId GetAlignmentStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.AlignmentStyles, transaction, styleName, "Alignment style");
  }

  public static ObjectId GetProfileStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.ProfileStyles, transaction, styleName, "Profile style");
  }

  public static ObjectId GetCorridorStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.CorridorStyles, transaction, styleName, "Corridor style");
  }

  public static ObjectId GetSurfaceStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.SurfaceStyles, transaction, styleName, "Surface style");
  }

  public static ObjectId GetAlignmentLabelSetId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelSetStyles.AlignmentLabelSetStyles, transaction, styleName, "Alignment label set");
  }

  public static ObjectId GetProfileLabelSetId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelSetStyles.ProfileLabelSetStyles, transaction, styleName, "Profile label set");
  }

  public static ObjectId GetProfileViewStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    var styles = CivilObjectUtils.GetPropertyValue<object>(civilDoc.Styles, "ProfileViewStyles");
    return styles != null
      ? GetStyleId(styles, transaction, styleName, "Profile view style")
      : ObjectId.Null;
  }

  public static ObjectId GetProfileViewBandSetId(CivilDocument civilDoc, Transaction transaction, string? bandSetName)
  {
    if (string.IsNullOrWhiteSpace(bandSetName))
    {
      return ObjectId.Null;
    }

    // 2026-08-16: 与 listStyles objectType:'profileviewbandset' 统一用同一集合
    // （LabelSetStyles.ProfileViewBandSetStyles 与 Styles.ProfileViewBandSetStyles 不是同一集合）
    var bandSetStyles = CivilObjectUtils.GetPropertyValue<object>(civilDoc.Styles, "ProfileViewBandSetStyles");
    return bandSetStyles != null
      ? GetStyleId(bandSetStyles, transaction, bandSetName, "Profile view band set")
      : ObjectId.Null;
  }

  public static ObjectId GetParcelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.ParcelStyles, transaction, styleName, "Parcel style");
  }

  public static ObjectId GetParcelAreaLabelStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.LabelStyles.ParcelLabelStyles.AreaLabelStyles, transaction, styleName, "Parcel label style");
  }

  public static ObjectId GetSectionViewStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return GetStyleId(civilDoc.Styles.SectionViewStyles, transaction, styleName, "Section view style");
  }

  public static ObjectId GetSectionViewBandSetId(CivilDocument civilDoc, Transaction transaction, string? bandSetName)
  {
    return string.IsNullOrWhiteSpace(bandSetName)
      ? ObjectId.Null
      : GetStyleId(civilDoc.Styles.SectionViewBandSetStyles, transaction, bandSetName, "Section view band set");
  }

  public static ObjectId GetGroupPlotStyleId(CivilDocument civilDoc, Transaction transaction, string? styleName)
  {
    return string.IsNullOrWhiteSpace(styleName)
      ? ObjectId.Null
      : GetStyleId(civilDoc.Styles.GroupPlotStyles, transaction, styleName, "Group plot style");
  }

  public static string? GetFirstStyleName(object? collection, Transaction transaction)
  {
    foreach (var objectId in EnumerateObjectIds(collection))
    {
      if (objectId == ObjectId.Null)
      {
        continue;
      }

      var style = transaction.GetObject(objectId, OpenMode.ForRead);
      return CivilObjectUtils.GetName(style);
    }

    return null;
  }

  /// <summary>
  /// 2026-12-16: 名字给了但查不到 → 抛 OBJECT_NOT_FOUND（带候选名），不再静默回退到第一个样式。
  /// 旧实现返回 fallback = 集合里第一个样式 —— style 拼错时对象被套上别的样式（createAlignment/createSurface 这类调用方还报 verified:true）。
  /// styleName 为空仍回退第一个（= 不指定，用默认样式）。
  /// </summary>
  private static ObjectId GetStyleId(object collection, Transaction transaction, string? styleName, string kind = "Style")
  {
    var fallback = ObjectId.Null;
    var names = new List<string?>();

    foreach (var objectId in EnumerateObjectIds(collection))
    {
      if (objectId == ObjectId.Null)
      {
        continue;
      }

      if (fallback == ObjectId.Null)
      {
        fallback = objectId;
      }

      var style = transaction.GetObject(objectId, OpenMode.ForRead);
      var foundName = CivilObjectUtils.GetName(style);
      names.Add(foundName);

      if (string.IsNullOrWhiteSpace(styleName))
      {
        continue;
      }

      if (string.Equals(foundName, styleName, StringComparison.OrdinalIgnoreCase))
      {
        return objectId;
      }
    }

    if (!string.IsNullOrWhiteSpace(styleName))
    {
      throw new JsonRpcDispatchException("CIVIL3D.OBJECT_NOT_FOUND", CivilObjectUtils.NotFoundHint(kind, styleName, names));
    }

    return fallback;
  }

  private static IEnumerable<ObjectId> EnumerateObjectIds(object? collection)
  {
    if (collection is ObjectIdCollection objectIds)
    {
      foreach (ObjectId objectId in objectIds)
      {
        yield return objectId;
      }

      yield break;
    }

    if (collection is IEnumerable enumerable)
    {
      foreach (var item in enumerable)
      {
        if (item is ObjectId objectId)
        {
          yield return objectId;
        }
      }
    }
  }
}
