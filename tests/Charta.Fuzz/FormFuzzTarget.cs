using Charta.PDFFiller;

namespace Charta.Fuzz;

/// <summary>
/// The one exercise sequence of the <c>form</c> fuzz target, through the public API of Charta.PDFFiller only: open
/// without a password, fill every field with fixed values (text "x", check boxes checked, the first option of radio
/// groups and choices), save with <see cref="SaveMode.Auto"/> to a null stream, then save again with
/// <see cref="FlattenScope.All"/>. Shared (linked) with the package-side corpus replay and mutation tests, so it must
/// not depend on SharpFuzz.
/// <para>
/// The contract: only <see cref="PdfFormException"/> (and its <see cref="PdfFormPasswordException"/>) may escape the
/// package on any input. The fixed calls may also throw what their documentation names for a value the document
/// itself supplies: <see cref="ArgumentException"/> from <see cref="RadioGroupField.Select"/> and
/// <see cref="ChoiceField.Select"/> (an option that cannot be selected, or text with an unpaired surrogate). Anything
/// else escapes and is a finding.
/// </para>
/// </summary>
internal static class FormFuzzTarget
{
    // A harness must not hang: bound the number of fields filled per input.
    private const int MaxFields = 1_000;

    public static void Run(ReadOnlyMemory<byte> data)
    {
        try
        {
            using var form = PdfForm.Open(data.ToArray());
            foreach (var field in form.Fields.Take(MaxFields))
            {
                Fill(field);
            }

            form.Save(Stream.Null);
            form.Save(Stream.Null, new PdfFormSaveOptions { Flatten = FlattenScope.All });
        }
        catch (PdfFormException)
        {
            // PdfFormPasswordException is a PdfFormException.
        }
    }

    private static void Fill(FormField field)
    {
        switch (field)
        {
            case TextField text:
                text.SetValue("x");
                break;
            case CheckBoxField box:
                box.Check();
                break;
            case RadioGroupField radio when radio.Options.Count > 0:
                try
                {
                    radio.Select(radio.Options[0]);
                }
                catch (ArgumentException)
                {
                    // Documented: a value the group cannot select.
                }

                break;
            case ChoiceField choice when choice.Options.Count > 0:
                try
                {
                    choice.Select(choice.Options[0].ExportValue);
                }
                catch (ArgumentException)
                {
                    // Documented: a value that is not an option, or text with an unpaired surrogate.
                }

                break;
        }
    }
}
