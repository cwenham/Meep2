namespace Meep2.Modules;

/// <summary>How <see cref="Save"/> writes to its file.</summary>
public enum SaveMode
{
    /// <summary>Add each message to the end of the file, followed by a new line.</summary>
    Append,

    /// <summary>
    /// Replace the file with each message, all at once, so that being stopped part-way leaves the old one. A device, a
    /// named pipe and a few other things that can't be replaced are written over where they are.
    /// </summary>
    Overwrite,
}
