using System.Runtime.CompilerServices;

// 文件路径、原件核验及暂存类型已移至独立的纯 BCL 组件，旧二进制仍按原名解析。
[assembly: TypeForwardedTo(typeof(CRS.Common.Integrity.ContentFingerprint))]
[assembly: TypeForwardedTo(typeof(CRS.Common.Integrity.VerifiedContentLease))]
[assembly: TypeForwardedTo(typeof(CRS.IO.AuthenticatedJsonFile))]
[assembly: TypeForwardedTo(typeof(CRS.IO.PhysicalPathGuard))]
[assembly: TypeForwardedTo(typeof(CRS.IO.Staging.DocumentUploadRequest))]
[assembly: TypeForwardedTo(typeof(CRS.IO.Staging.StagedDocumentReference))]
[assembly: TypeForwardedTo(typeof(CRS.IO.Staging.StagedDocumentStatus))]
[assembly: TypeForwardedTo(typeof(CRS.IO.Staging.StagedDocumentStore))]
[assembly: TypeForwardedTo(typeof(CRS.Serialization.StrictJson))]
