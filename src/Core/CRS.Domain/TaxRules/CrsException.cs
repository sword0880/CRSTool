using System.Text.Json.Serialization;

namespace CRS.Domain;

/// <summary>向应用和界面报告可读业务异常，避免未知错误正文直接暴露敏感信息。</summary>
/// 允许基础设施派生带固定分类的子类（如 Flex 失败类别），界面仍按 CrsException 展示其消息。
public class CrsException(string message) : Exception(message);
