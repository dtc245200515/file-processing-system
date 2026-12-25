namespace FileProcessing.Shared.Storage;

public class StoragePaths
{
    public StoragePaths(string? root = null)
    {
        Root = Path.GetFullPath(root ?? FindSolutionRoot() ?? Directory.GetCurrentDirectory());
        Directory.CreateDirectory(Path.Combine(Root, "data"));
        Directory.CreateDirectory(Path.Combine(Root, "uploads"));
        Directory.CreateDirectory(Path.Combine(Root, "results"));
    }

    public string Root { get; }

    public string ConnectionString => $"Data Source={Path.Combine(Root, "data", "fileprocessing.db")}";

    public string Upload(string path) => Path.Combine(Root, "uploads", FileName(path));

    public string Result(string path) => Path.Combine(Root, "results", FileName(path));

    // DB có thể chứa đường dẫn Linux (/app/...) do từng chạy bằng Docker, nên chỉ lấy tên file
    private static string FileName(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    // Trên máy dev: API và Worker cùng dùng thư mục chứa file .slnx. Trong Docker không có file này
    private static string? FindSolutionRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "FileProcessing.slnx")))
                return dir.FullName;
        }
        return null;
    }
}
