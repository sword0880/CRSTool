using System.Runtime.CompilerServices;
// 仅验证程序集可访问加密连接探针，生产前台不获得原生密钥或数据库访问口。
[assembly: InternalsVisibleTo("CRS.Tests.Infrastructure")]
[assembly: InternalsVisibleTo("CRS.Tests.Verification")]
[assembly: InternalsVisibleTo("CRS.Tests.PostgreSql")]
