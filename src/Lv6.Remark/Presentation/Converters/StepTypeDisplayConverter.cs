#region License Information (GPL v3)

/*
    Lv6.Remark - The UI-agnostic Editor library for ShareX
    Copyright (c) 2007-2026 ShareX Team

    This program is free software; you can redistribute it and/or
    modify it under the terms of the GNU General Public License
    as published by the Free Software Foundation; either version 2
    of the License, or (at your option) any later version.

    This program is distributed in the hope that it will be useful,
    but WITHOUT ANY WARRANTY; without even the implied warranty of
    MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
    GNU General Public License for more details.

    You should have received a copy of the GNU General Public License
    along with this program; if not, write to the Free Software
    Foundation, Inc., 51 Franklin Street, Fifth Floor, Boston, MA  02110-1301, USA.

    Optionally you can also view the license at <http://www.gnu.org/licenses/>.
*/

#endregion License Information (GPL v3)

using Avalonia.Data.Converters;
using Lv6.Remark.Core.Annotations;
using Lv6.Remark.Localization;
using System.Globalization;

namespace Lv6.Remark.Presentation.Converters
{
    public class StepTypeDisplayConverter : IValueConverter
    {
        public static readonly StepTypeDisplayConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            StepType stepType = value is StepType typedValue ? typedValue : StepType.Numeric;
            return stepType switch
            {
                StepType.Numeric => Strings.StepTypeDisplayConverter_Numeric,
                StepType.UppercaseLetter => Strings.StepTypeDisplayConverter_UppercaseLetter,
                StepType.LowercaseLetter => Strings.StepTypeDisplayConverter_LowercaseLetter,
                StepType.UppercaseRoman => Strings.StepTypeDisplayConverter_UppercaseRoman,
                StepType.LowercaseRoman => Strings.StepTypeDisplayConverter_LowercaseRoman,
                _ => Strings.StepTypeDisplayConverter_Numeric
            };
        }

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            return StepType.Numeric;
        }
    }
}
