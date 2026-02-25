using System;
using System.Collections.Generic;
using System.Drawing;
using ImageResizer.Configuration;
using ImageResizer.Util;
using Imageflow.Fluent;
using Imazen.Common.Issues;
using System.Linq;
using ImageResizer;

namespace ImageResizer.Plugins.Imageflow.Watermarks
{
    /// <summary>
    /// Configuration for a watermark
    /// </summary>
    internal class WatermarkConfig
    {
        /// <summary>
        /// The name of the watermark
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// The path to the watermark image
        /// </summary>
        public string Path { get; set; }

        /// <summary>
        /// Watermark-specific options
        /// </summary>
        public WatermarkOptions Options { get; set; }

        /// <summary>
        /// Preprocessing settings for the watermark image
        /// </summary>
        public Instructions PreprocessingQuery { get; set; }
    }

    /// <summary>
    /// Represents a parsed watermark configuration
    /// </summary>
    internal class WatermarkConfiguration
    {
        public string Name { get; set; }
        public List<WatermarkLayerConfig> Layers { get; set; } = new List<WatermarkLayerConfig>();

        public string CacheKey { get; set; }
    }

    /// <summary>
    /// Configuration for a single watermark layer
    /// </summary>
    internal class WatermarkLayerConfig
    {
        /// <summary>
        /// Path to the watermark image
        /// </summary>
        public string Path { get; set; }
        
        /// <summary>
        /// Query string for preprocessing the watermark image
        /// </summary>
        public Instructions PreprocessingQuery { get; set; }
        
        /// <summary>
        /// Imageflow watermark options
        /// </summary>
        public WatermarkOptions Options { get; set; }
        
        /// <summary>
        /// Whether this is a text layer (for future use)
        /// </summary>
        public bool IsTextLayer { get; set; }
        
        /// <summary>
        /// Original layer data for diagnostics
        /// </summary>
        public LegacyLayerInfo LegacyInfo { get; set; }
    }

    /// <summary>
    /// Stores original legacy layer information for diagnostics
    /// </summary>
    internal class LegacyLayerInfo
    {
        public DistanceUnit Left { get; set; }
        public DistanceUnit Top { get; set; }
        public DistanceUnit Right { get; set; }
        public DistanceUnit Bottom { get; set; }
        public DistanceUnit Width { get; set; }
        public DistanceUnit Height { get; set; }
        public string RelativeTo { get; set; }
        public ContentAlignment Align { get; set; }
        public bool Fill { get; set; }
        public string DrawAs { get; set; }
        public string ImageQuery { get; set; }

        // Text layer specific properties
        public string Text { get; set; }
        public bool Vertical { get; set; }
        public string Color { get; set; } // stored as string to be parsed later
        public string OutlineColor { get; set; }
        public string GlowColor { get; set; }
        public string Font { get; set; }
        public double Angle { get; set; }
        public int FontSize { get; set; }
        public string Style { get; set; }
        public int OutlineWidth { get; set; }
        public int GlowWidth { get; set; }
        public string Rendering { get; set; }
    }

    /// <summary>
    /// Represents a distance value that can be either pixels or percentage
    /// </summary>
    internal class DistanceUnit
    {
        public enum Units { Pixels, Percentage }
        
        public double Value { get; set; }
        public Units Type { get; set; }
        
        public DistanceUnit(double value, Units type)
        {
            Value = value;
            Type = type;
        }
        
        /// <summary>
        /// Parses a string value into a DistanceUnit
        /// </summary>
        public static DistanceUnit TryParse(string value)
        {
            if (string.IsNullOrEmpty(value)) return null;
            
            value = value.Trim();
            Units type = Units.Pixels;
            
            if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - 2);
                type = Units.Pixels;
            }
            else if (value.EndsWith("%"))
            {
                value = value.Substring(0, value.Length - 1);
                type = Units.Percentage;
            }
            else if (value.EndsWith("percent", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - 7);
                type = Units.Percentage;
            }
            else if (value.EndsWith("pct", StringComparison.OrdinalIgnoreCase))
            {
                value = value.Substring(0, value.Length - 3);
                type = Units.Percentage;
            }
            
            if (double.TryParse(value, System.Globalization.NumberStyles.Float, 
                System.Globalization.CultureInfo.InvariantCulture, out double val))
            {
                return new DistanceUnit(val, type);
            }
            
            return null;
        }
        
        public override string ToString()
        {
            return Type == Units.Pixels 
                ? $"{Value}px" 
                : $"{Value}%";
        }
    }

    /// <summary>
    /// Configuration issue for watermark diagnostics
    /// </summary>
    internal class WatermarkConfigIssue : IIssue
    {
        public string Source => "WatermarkPlugin.Imageflow";
        public IssueSeverity Severity { get; set; }
        public string Summary { get; set; }
        public string Details { get; set; }
        public string AffectedNode { get; set; }
        
        public int Hash()
        {
            return (Source + Severity + Summary + Details + AffectedNode).GetHashCode();
        }
    }

  
} 