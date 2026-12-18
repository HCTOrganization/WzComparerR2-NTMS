using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace WzComparerR2.CharaSim
{
    public class SkillPropertyResolver : ISkillPropertyResolver
    {
        public SkillPropertyResolver(Skill skill, int level, bool applyPerJobProperties = false)
        {
            this.skill = skill ?? throw new ArgumentNullException(nameof(skill));
            this.level = level;
            this.currentProperties = skill.GetCommon(level);
            if (applyPerJobProperties && skill.PerJobAttackInfo.Count > 0)
            {
                this.perJobProperties = skill.PerJobAttackInfo.ElementAt(skill.PerJobIndex).Value;
            }
        }

        private readonly Skill skill;
        private readonly int level;
        private readonly Dictionary<string, string> currentProperties;
        private readonly Dictionary<string, string> perJobProperties;

        public bool TryResolve(string propertyName, int? skillId, int? skillLevel, out ResolvedSkillProperty value)
        {
            if (skillId == null || skillId == this.skill.SkillID)
            {
                int evaluationLevel = skillLevel ?? this.level;
                var properties = evaluationLevel == this.level
                    ? this.currentProperties
                    : this.skill.GetCommon(evaluationLevel);
                if (TryGetProperty(this.perJobProperties, propertyName, out string expression)
                    || TryGetProperty(properties, propertyName, out expression))
                {
                    value = new ResolvedSkillProperty(expression, evaluationLevel);
                    return true;
                }
                if (TryGetRangePercent(this.skill, propertyName, evaluationLevel, out value))
                {
                    return true;
                }
                if (SkillPropertyAlias.TryResolve(this.perJobProperties, properties, propertyName, evaluationLevel, out value))
                {
                    return true;
                }
            }
            else
            {
                Skill target = this.FindSkill(skillId.Value);
                if (target != null && target.MaxLevel > 0)
                {
                    // we don't know which level should be used for the referenced summary, so we always use the max level.
                    Dictionary<string, string> targetProps = target.GetCommon(target.MaxLevel);
                    if (TryGetProperty(targetProps, propertyName, out string expression))
                    {
                        value = new ResolvedSkillProperty(expression, target.MaxLevel);
                        return true;
                    }
                    if (TryGetRangePercent(target, propertyName, target.MaxLevel, out value))
                    {
                        return true;
                    }
                    if (SkillPropertyAlias.TryResolve(null, targetProps, propertyName, target.MaxLevel, out value))
                    {
                        return true;
                    }
                }
            }

            value = default;
            return false;
        }

        /// <summary>
        /// <c>#rb</c>：以「該等級攻擊範圍面積 ÷ 最高等級攻擊範圍面積 × 100」計算，
        /// 四捨五入到小數 1 位。
        /// </summary>
        private static bool TryGetRangePercent(Skill skill, string propertyName, int level,
            out ResolvedSkillProperty value)
        {
            value = default;
            if (!string.Equals(propertyName, "rb", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            double? percent = skill.GetRangeAreaPercent(level);
            if (!percent.HasValue)
            {
                return false;
            }
            value = new ResolvedSkillProperty(
                percent.Value.ToString("0.0", CultureInfo.InvariantCulture), level);
            return true;
        }

        protected virtual Skill FindSkill(int skillId)
        {
            return null;
        }

        private static bool TryGetProperty(Dictionary<string, string> properties, string propertyName, out string expression)
        {
            if (properties != null)
            {
                foreach (var property in properties)
                {
                    if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase)
                        && property.Value != null)
                    {
                        expression = property.Value;
                        return true;
                    }
                }
            }

            expression = null;
            return false;
        }
    }

    /// <summary>
    /// Resolves properties from a plain dictionary, e.g. item overseas constants.
    /// </summary>
    public class DictionarySkillPropertyResolver : ISkillPropertyResolver
    {
        public DictionarySkillPropertyResolver(Dictionary<string, string> properties)
        {
            this.properties = properties;
        }

        private readonly Dictionary<string, string> properties;

        public bool TryResolve(string propertyName, int? skillId, int? skillLevel, out ResolvedSkillProperty value)
        {
            if (skillId == null && this.properties != null)
            {
                foreach (var property in this.properties)
                {
                    if (string.Equals(property.Key, propertyName, StringComparison.OrdinalIgnoreCase)
                        && property.Value != null)
                    {
                        value = new ResolvedSkillProperty(property.Value, skillLevel);
                        return true;
                    }
                }
                if (SkillPropertyAlias.TryResolve(null, this.properties, propertyName, skillLevel ?? 0, out value))
                {
                    return true;
                }
            }

            value = default;
            return false;
        }
    }

    /// <summary>
    /// スキル説明で使われる派生タグ（別名・計算タグ）を、実プロパティから解決する共通ロジック:
    /// <list type="bullet">
    /// <item><c>M</c> → <c>mastery</c>（別名）。</item>
    /// <item><c>abs&lt;Base&gt;</c> → <c>abs(&lt;Base&gt;)</c>（例: <c>absX</c> = |x|、<c>absPdd</c> = |pdd|）。</item>
    /// <item><c>&lt;Base&gt;SubHun</c> → <c>(&lt;Base&gt;) - 100</c>、<c>&lt;Base&gt;AddHun</c> → <c>(&lt;Base&gt;) + 100</c>。</item>
    /// </list>
    /// </summary>
    internal static class SkillPropertyAlias
    {
        public static bool TryResolve(
            Dictionary<string, string> perJobProperties, Dictionary<string, string> properties,
            string propertyName, int evaluationLevel, out ResolvedSkillProperty value)
        {
            value = default;
            if (string.IsNullOrEmpty(propertyName))
            {
                return false;
            }

            // M → mastery（単純な別名。大文字 M のみ。小文字 m は別プロパティのことがあるため扱わない）
            if (string.Equals(propertyName, "M", StringComparison.Ordinal))
            {
                if (TryGet(perJobProperties, properties, "mastery", out string masteryExpr))
                {
                    value = new ResolvedSkillProperty(masteryExpr, evaluationLevel);
                    return true;
                }
                return false;
            }

            // abs<Base> → abs(<Base>)（先頭大文字のベース名に限定: absX, absPdd…）
            if (propertyName.StartsWith("abs", StringComparison.Ordinal) && propertyName.Length > 3
                && char.IsUpper(propertyName[3]))
            {
                string baseName = char.ToLowerInvariant(propertyName[3]) + propertyName.Substring(4);
                if (TryGet(perJobProperties, properties, baseName, out string baseExpr))
                {
                    value = new ResolvedSkillProperty("abs(" + baseExpr + ")", evaluationLevel);
                    return true;
                }
            }

            // <Base>SubHun → (<Base>) - 100 ; <Base>AddHun → (<Base>) + 100
            foreach (var suffix in SubAddHunSuffixes)
            {
                if (propertyName.Length > suffix.Key.Length
                    && propertyName.EndsWith(suffix.Key, StringComparison.Ordinal))
                {
                    string baseName = propertyName.Substring(0, propertyName.Length - suffix.Key.Length);
                    if (TryGet(perJobProperties, properties, baseName, out string baseExpr))
                    {
                        value = new ResolvedSkillProperty("(" + baseExpr + ")" + suffix.Value + "100", evaluationLevel);
                        return true;
                    }
                }
            }

            return false;
        }

        private static readonly KeyValuePair<string, string>[] SubAddHunSuffixes =
        {
            new KeyValuePair<string, string>("SubHun", "-"),
            new KeyValuePair<string, string>("AddHun", "+"),
        };

        private static bool TryGet(
            Dictionary<string, string> perJobProperties, Dictionary<string, string> properties,
            string baseName, out string expression)
        {
            expression = null;
            foreach (var dict in new[] { perJobProperties, properties })
            {
                if (dict == null)
                {
                    continue;
                }
                foreach (var property in dict)
                {
                    if (string.Equals(property.Key, baseName, StringComparison.OrdinalIgnoreCase)
                        && property.Value != null)
                    {
                        expression = property.Value;
                        return true;
                    }
                }
            }
            return false;
        }
    }
}