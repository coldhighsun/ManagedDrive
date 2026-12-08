namespace ManagedDrive.Tests;

public sealed class DirectoryEnumerationTests
{
    [Fact]
    public void Build_Root_OmitsDotAndDotDot()
    {
        // The root has no parent, matching how NTFS/FAT never carry "." / ".." for a volume's
        // root — only subdirectories do.
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\file.txt", MakeFile());

        var names = Enumerate(map, "\\", pattern: null, marker: null);

        Assert.Equal(new[] { "file.txt" }, names);
    }

    [Fact]
    public void Build_Root_ListsOnlyDirectChildren()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\nested.txt", MakeFile());
        map.Add("\\top.txt", MakeFile());

        var names = Enumerate(map, "\\", pattern: null, marker: null);

        Assert.Equal(new[] { "Sub", "top.txt" }, names);
    }

    [Fact]
    public void Build_Root_AppliesGlobPatternToChildren()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\a.txt", MakeFile());
        map.Add("\\b.doc", MakeFile());
        map.Add("\\c.txt", MakeFile());

        var names = Enumerate(map, "\\", pattern: "*.txt", marker: null);

        Assert.Equal(new[] { "a.txt", "c.txt" }, names);
    }

    [Fact]
    public void Build_NonRootDirectory_IncludesDotAndDotDotFirst()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\file.txt", MakeFile());

        var names = Enumerate(map, "\\Sub", pattern: null, marker: null);

        Assert.Equal(new[] { ".", "..", "file.txt" }, names);
    }

    [Fact]
    public void Build_NonRootDirectory_AppliesGlobPatternToChildrenOnly()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\a.txt", MakeFile());
        map.Add("\\Sub\\b.doc", MakeFile());
        map.Add("\\Sub\\c.txt", MakeFile());

        var names = Enumerate(map, "\\Sub", pattern: "*.txt", marker: null);

        Assert.Equal(new[] { ".", "..", "a.txt", "c.txt" }, names);
    }

    [Fact]
    public void Build_MarkerSkipsDotAndDotDot()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\file.txt", MakeFile());

        var names = Enumerate(map, "\\Sub", pattern: null, marker: "..");

        Assert.Equal(new[] { "file.txt" }, names);
    }

    [Fact]
    public void Build_MarkerIsDot_ResumesWithDotDotAndChildren()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\-early.txt", MakeFile());
        map.Add("\\Sub\\file.txt", MakeFile());

        var names = Enumerate(map, "\\Sub", pattern: null, marker: ".");

        Assert.Equal(new[] { "..", "-early.txt", "file.txt" }, names);
    }

    [Theory]
    [InlineData("-0001.txt")]
    [InlineData(" leading-space.txt")]
    [InlineData("(copy).txt")]
    [InlineData(".!hidden")]
    public void Build_MarkerIsChildSortingBeforeDots_ResumesAfterThatChildOnly(string earlyName)
    {
        // Such a child sorts before "." / ".." case-insensitively; it must still be treated as a
        // child marker, or the next page restarts from the top and paging never ends.
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        map.Add("\\Sub", MakeDir());
        map.Add("\\Sub\\" + earlyName, MakeFile());
        map.Add("\\Sub\\file.txt", MakeFile());

        var names = Enumerate(map, "\\Sub", pattern: null, marker: earlyName);

        Assert.Equal(new[] { "file.txt" }, names);
    }

    private static List<string> Enumerate(FileNodeMap map, string dirPath, string? pattern, string? marker)
    {
        map.TryGet(dirPath, out var dir);
        var context = DirectoryEnumeration.Build(map, dir!, pattern, marker);

        var names = new List<string>();
        while (context.TryNext(out var name, out _))
        {
            names.Add(name!);
        }

        return names;
    }

    private static FileNode MakeDir() => new()
    {
        FileInfo = { FileAttributes = (uint)FileAttributes.Directory },
    };

    private static FileNode MakeFile() => new()
    {
        FileInfo = { FileAttributes = (uint)FileAttributes.Normal },
    };

    /// <summary>
    /// A directory larger than one batch lists every child once, in order, across batch borders
    /// that fall on subdirectories with content of their own.
    /// </summary>
    /// <param name="caseSensitive">The name comparison of the disk.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Build_ManyChildren_ListsEachOnceAcrossBatches(bool caseSensitive)
    {
        var map = new FileNodeMap(caseSensitive);
        map.Add("\\", MakeDir());
        var expected = new List<string>();
        for (var i = 0; i < 3000; i++)
        {
            var name = $"item{i:D5}";
            expected.Add(name);
            map.Add($"\\{name}", MakeDir());
            map.Add($"\\{name}\\inner.txt", MakeFile());
        }

        var names = Enumerate(map, "\\", pattern: null, marker: null);

        Assert.Equal(expected, names);
    }

    /// <summary>
    /// Batches whose names the pattern all rejects do not end the enumeration.
    /// </summary>
    [Fact]
    public void Build_PatternMatchingOnlyAfterTheFirstBatch_StillFindsTheMatch()
    {
        var map = new FileNodeMap();
        map.Add("\\", MakeDir());
        for (var i = 0; i < DirContext.FirstBatchSize * 5; i++)
        {
            map.Add($"\\a{i:D5}.log", MakeFile());
        }

        map.Add("\\z.txt", MakeFile());

        var names = Enumerate(map, "\\", pattern: "*.txt", marker: null);

        Assert.Equal(new[] { "z.txt" }, names);
    }
}
