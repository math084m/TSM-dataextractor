using System.Text;

namespace TsmDataExtractor.Csv;

/// <summary>Minimal RFC 4180 reader: comma separated, double-quote escaping, quoted line breaks.</summary>
public static class CsvReader
{
    public static IEnumerable<IReadOnlyList<string>> ReadRecords(TextReader reader)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var hasContent = false;

        int c;
        while ((c = reader.Read()) != -1)
        {
            var ch = (char)c;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"')
                    {
                        reader.Read();
                        field.Append('"');
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            switch (ch)
            {
                case '"':
                    inQuotes = true;
                    hasContent = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    hasContent = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    if (hasContent)
                    {
                        fields.Add(field.ToString());
                        yield return fields.ToArray();
                    }

                    fields.Clear();
                    field.Clear();
                    hasContent = false;
                    break;
                default:
                    field.Append(ch);
                    hasContent = true;
                    break;
            }
        }

        if (inQuotes)
        {
            throw new InvalidDataException("CSV ended inside a quoted field.");
        }

        if (hasContent)
        {
            fields.Add(field.ToString());
            yield return fields.ToArray();
        }
    }
}
