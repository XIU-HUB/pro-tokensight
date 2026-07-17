using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;

namespace CodexQuotaWidget
{
    internal static class JsonHelpers
    {
        public static IDictionary<string, object> AsObject(object value)
        {
            return value as IDictionary<string, object>;
        }

        public static IDictionary<string, object> GetObject(IDictionary<string, object> source, string key)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value))
            {
                return null;
            }

            return AsObject(value);
        }

        public static string GetString(IDictionary<string, object> source, string key)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value) || value == null)
            {
                return null;
            }

            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }

        public static int GetInt(IDictionary<string, object> source, string key, int fallback)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value) || value == null)
            {
                return fallback;
            }

            try
            {
                return Convert.ToInt32(value, CultureInfo.InvariantCulture);
            }
            catch (Exception error)
            {
                if (error is FormatException || error is InvalidCastException || error is OverflowException)
                {
                    return fallback;
                }

                throw;
            }
        }

        public static long? GetNullableLong(IDictionary<string, object> source, string key)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value) || value == null)
            {
                return null;
            }

            try
            {
                return Convert.ToInt64(value, CultureInfo.InvariantCulture);
            }
            catch (Exception error)
            {
                if (error is FormatException || error is InvalidCastException || error is OverflowException)
                {
                    return null;
                }

                throw;
            }
        }

        public static bool GetBool(IDictionary<string, object> source, string key, bool fallback)
        {
            object value;
            if (source == null || !source.TryGetValue(key, out value) || value == null)
            {
                return fallback;
            }

            try
            {
                return Convert.ToBoolean(value, CultureInfo.InvariantCulture);
            }
            catch (Exception error)
            {
                if (error is FormatException || error is InvalidCastException)
                {
                    return fallback;
                }

                throw;
            }
        }

        public static object GetValue(IDictionary<string, object> source, string key)
        {
            object value;
            return source != null && source.TryGetValue(key, out value) ? value : null;
        }

        public static IDictionary<string, object> Dictionary(params object[] keysAndValues)
        {
            Dictionary<string, object> result = new Dictionary<string, object>();
            for (int index = 0; index + 1 < keysAndValues.Length; index += 2)
            {
                result[Convert.ToString(keysAndValues[index], CultureInfo.InvariantCulture)] = keysAndValues[index + 1];
            }

            return result;
        }
    }
}
