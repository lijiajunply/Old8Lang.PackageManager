# Old8Lang Package Manager (o8pm)

基于 NuGet 设计思路实现的现代化多语言包管理系统，为 Old8Lang 提供完整的包生态解决方案，同时支持 Python、JavaScript/TypeScript 包的解析与托管。

## 📋 项目概述

Old8Lang Package Manager 是一个完整的包管理系统，参考了 NuGet 的核心设计模式。它包含 CLI 工具、ASP.NET Core REST API 服务端、SQLite/PostgreSQL/SQL Server 数据层、Vue 3 Web 管理界面，覆盖包的创建、打包、签名、发布、搜索、解析、安装和管理等全生命周期操作。

### 🌟 主要特性

- ✅ **包类型隔离**: 普通库包（`library`）与项目模板包（`template`）分离，防止类型混淆
- ✅ **多语言包解析**: 支持 `.o8pkg`、`.whl`、`.tar.gz`、`.tgz` 等格式
- ✅ **智能依赖解析**: 回溯算法解决复杂依赖冲突，支持依赖树/依赖图与循环依赖检测
- ✅ **多源管理**: 本地源、远程源、私有源统一管理
- ✅ **版本兼容性**: 语义化版本控制和版本范围约束
- ✅ **包签名与证书**: RSA 数字签名、X.509 证书生成/管理、信任证书列表
- ✅ **包质量评分**: 完整性、稳定性、维护性、安全性、社区、文档六个维度评分
- ✅ **多种存储后端**: FileSystem、AWS S3、MinIO、Azure Blob（抽象存储层）
- ✅ **多数据库支持**: SQLite（默认）、PostgreSQL、SQL Server
- ✅ **身份认证**: Cookie / OIDC（GitHub、Google、自定义）登录与 API 密钥认证
- ✅ **国际化**: 服务端资源文件（en / zh-CN）与前端 Vue i18n（en / zh-CN）
- ✅ **Web 界面**: 基于 Vue 3 + TypeScript + Naive UI + Tailwind CSS
- ✅ **容器化部署**: 提供 Dockerfile 与 Docker Compose 配置

## 🏗️ 系统架构

```
┌─────────────────────────────────────────────────────────────┐
│                    Frontend (Vue 3)                        │
│  Home / Search / Package / Upload / Profile / Docs / Login │
└─────────────────────────────────────────────────────────────┘
                              │ HTTP
┌─────────────────────────────────────────────────────────────┐
│                   Backend (ASP.NET Core 10)                │
│  Controllers: Packages / Signatures / Auth / Admin         │
│  Services: 包管理、搜索、质量评分、依赖分析、签名、存储      │
│  Middleware: 本地化、API Key 认证、授权策略                  │
└─────────────────────────────────────────────────────────────┘
                              │
┌─────────────────────────────────────────────────────────────┐
│                 Storage & Data Layer                       │
│  包存储: FileSystem / S3 / MinIO / Azure Blob              │
│  数据库: SQLite / PostgreSQL / SQL Server (EF Core)        │
│  缓存:   Redis (可选)                                       │
└─────────────────────────────────────────────────────────────┘
```

### 解决方案结构

| 项目 | 说明 |
|------|------|
| `Old8Lang.PackageManager.Core` | 核心库：包源管理、依赖解析、安装器、版本管理、配置管理、打包归档、包签名 |
| `Old8Lang.PackageManager.Example` | CLI 可执行程序（命令名 `o8pm`） |
| `Old8Lang.PackageManager.Server` | ASP.NET Core Web API 服务端 |
| `Old8Lang.PackageManager.Tests` | xUnit + FluentAssertions + Moq 测试项目 |
| `frontend/` | Vue 3 + TypeScript Web 界面 |

### 核心组件

- **包源管理 (`PackageSourceManager`)**: 管理多个包源（本地目录 / 远程 HTTP）
- **依赖解析器 (`DefaultPackageResolver`)**: 回溯算法解析依赖、检测冲突与循环依赖
- **包安装器 (`DefaultPackageInstaller`)**: 安装、卸载包
- **包恢复器 (`PackageRestorer`)**: 按 `o8packages.json` 批量还原依赖
- **版本管理器 (`VersionManager`)**: 语义化版本解析与约束检查
- **包配置管理器 (`DefaultPackageConfigurationManager`)**: 读写 `o8packages.json`
- **包归档服务 (`PackageArchiveService`)**: 校验、打包、解包 `.o8pkg`
- **包签名服务 (`PackageSignatureService`)**: RSA-2048 签名与验证、证书管理
- **质量评分服务 (`PackageQualityService`)**: 六维度包质量评分
- **依赖分析服务 (`PackageDependencyService`)**: 依赖树、依赖图、循环依赖检测

## 🌐 多语言与包类型

### 支持的包格式

| 语言 | 包格式 | 说明 |
|------|--------|------|
| **Old8Lang** | `.o8pkg` | 原生包格式（ZIP 归档） |
| **Python** | `.whl`, `.tar.gz` | 解析 wheel/PyPI 元数据 |
| **JavaScript / TypeScript** | `.tgz` | 解析 `package.json` 元数据 |

服务端支持按语言筛选包（Old8Lang、Python、JavaScript/TypeScript 等）。

### 包类型

| 类型 | 元数据文件 | 说明 |
|------|-----------|------|
| `library`（默认） | `o8package.json` 或 `package.json` | 普通代码库/依赖包 |
| `template` | `o8templates.json` | 项目模板包，仅包含模板清单与模板目录，不含可执行入口 |

规则说明：

- 库包元数据优先读取 `o8package.json`，同时兼容 `package.json`
- 纯模板包只含 `o8templates.json`，其中 `templates` 必须是非空的相对路径数组；**禁止**与 `o8package.json` 混用
- 上传时声明的 `PackageType` 必须与归档实际类型一致，否则服务端拒绝（类型隔离）
- 查询接口支持按 `packageType` 过滤，`template` 与 `library` 互不可见

## 📦 包格式与结构

### Old8Lang 包格式 (.o8pkg)

```
MyPackage.1.0.0.o8pkg (ZIP 格式)
├── o8package.json            # 包元数据（兼容 package.json）
├── lib/                      # 编译后的库文件
│   ├── old8lang-1.0/
│   │   └── MyPackage.o8
│   └── old8lang-1.1/
│       └── MyPackage.o8
├── docs/                     # 文档文件
├── examples/                 # 示例代码
└── tools/                    # 工具脚本
```

打包时会自动忽略 `.git`、`.vs`、`.idea`、`dist`、`packages`、`bin`、`obj`、`node_modules` 等目录。

### 库包元数据示例

```json
{
  "id": "MyPackage",
  "version": "1.0.0",
  "packageType": "library",
  "description": "一个实用的 Old8Lang 工具包",
  "author": "Developer Name",
  "tags": ["utility", "tools", "old8lang"],
  "dependencies": {
    "Logger": ">=1.2.0"
  }
}
```

依赖也可写成数组形式：

```json
{
  "dependencies": [
    { "packageId": "Logger", "versionRange": ">=1.2.0", "isRequired": true }
  ]
}
```

同时兼容 Old8Lang `o8package.json` 的 `projectName` / `references` 写法（会忽略 `isDevDependency` 的引用）。

### 模板包清单示例 (o8templates.json)

```json
{
  "packageId": "Company.Templates",
  "version": "1.2.0",
  "author": "Company",
  "description": "公司项目模板集合",
  "templates": [
    "templates/web-app",
    "templates/console-app"
  ]
}
```

### 项目配置文件 (o8packages.json)

```json
{
  "Version": "1.0.0",
  "ProjectName": "MyOld8LangProject",
  "Framework": "old8lang-1.0",
  "InstallPath": "packages",
  "Sources": [
    {
      "Name": "Old8Lang Official",
      "Source": "https://packages.old8lang.org/v3/index.json",
      "IsEnabled": true
    },
    {
      "Name": "Local Packages",
      "Source": "./local-packages",
      "IsEnabled": true
    }
  ],
  "References": [
    {
      "PackageId": "Logger",
      "Version": "1.2.0",
      "IsDevDependency": false
    }
  ]
}
```

支持的版本范围：`1.0.0`、`1.0.*`、`>=1.0.0`、`<=2.0.0`、`>1.0.0 <2.0.0`、`~1.0.0`、`^1.0.0`

## 🚀 快速开始

### 环境要求

- **.NET 10.0 SDK**
- **Node.js 18+**（前端开发）
- **Docker & Docker Compose**（可选，容器部署）
- **Git**

### 后端开发

```bash
# 还原依赖并构建
dotnet restore
dotnet build Old8Lang.PackageManager.sln

# 运行 API 服务端（默认 http://localhost:5000，HTTPS http://localhost:5001）
dotnet run --project Old8Lang.PackageManager.Server

# 运行 CLI 工具
dotnet run --project Old8Lang.PackageManager.Example -- help
```

数据库迁移会在服务端启动时自动执行（关系型数据库调用 `MigrateAsync`），无需手动初始化。

环境变量配置可参考 [Old8Lang.PackageManager.Server/.env.example](Old8Lang.PackageManager.Server/.env.example)：启动时会自动加载工作目录下的 `.env` 文件（若存在）。详见 [CONFIGURATION.md](Old8Lang.PackageManager.Server/CONFIGURATION.md)。

### 前端开发

```bash
cd frontend

npm install
npm run dev      # 开发服务器，默认 http://localhost:3000

npm run build    # 生产构建（含 vue-tsc 类型检查）
npm run preview  # 预览生产构建

npm run lint
npm run lint:style
```

前端默认 API 地址通过 `frontend/.env.development` 中的 `VITE_API_BASE_URL` 配置（默认 `http://localhost:5000/api`），Vite 开发服务器同时配置了 `/api`、`/simple`、`/pypi`、`/npm` 代理。

### 数据库支持

通过 `DatabaseProvider` 选择数据库（默认 `SQLite`）：

| 值 | 数据库 | 连接字符串配置项 |
|----|--------|-----------------|
| `SQLite` | SQLite（默认，`packages.db`） | `ConnectionStrings:DefaultConnection` |
| `PostgreSQL` | PostgreSQL | `ConnectionStrings:PostgresConnection` |
| `SQLServer` | SQL Server | `ConnectionStrings:DefaultConnection` |

```bash
# 手动执行迁移（可选）
cd Old8Lang.PackageManager.Server
dotnet ef database update
```

### Docker 部署

使用根目录 Dockerfile 构建服务端镜像：

```bash
docker build -t o8pm-server .
docker run -d -p 5000:80 -v o8pm-packages:/app/packages o8pm-server
```

仓库同时提供 `docker-compose.yml`，编排 PostgreSQL、Redis、后端与前端服务（前端端口 3000，后端端口 5000）。

### 服务端口与入口

- **前端**: http://localhost:3000
- **后端 API**: http://localhost:5000（HTTPS: 5001）
- **Swagger UI**: http://localhost:5000/swagger（仅 Development）
- **Scalar API 文档**: http://localhost:5000/scalar/v1（仅 Development）
- **健康检查**: http://localhost:5000/health
- **Redis**: localhost:6379（可选缓存）

## 🔧 CLI 命令

CLI 位于 `Old8Lang.PackageManager.Example` 项目，可通过 `dotnet run --project Old8Lang.PackageManager.Example -- <command>` 运行：

```bash
# 查看帮助
o8pm help

# 包管理
o8pm add <package-id> [version]    # 添加包到项目并安装
o8pm remove <package-id>           # 移除包
o8pm restore                       # 按 o8packages.json 还原所有包
o8pm search <term>                 # 搜索包

# 包归档
o8pm pack <source-folder> [--output <output-path>]
o8pm unpack <o8pkg-file> [<destination>]

# 包签名与证书
o8pm sign <package-path> [--cert <cert-path>] [--cert-password <password>]
o8pm verify <package-path>
o8pm cert generate <name> [--email <email>] [--years <years>] [--output <path>]
o8pm cert info <cert-path>
o8pm cert export <cert-path> <output-path> [--password <password>]
```

示例：

```bash
# 打包当前目录下的包
o8pm pack ./MyPackage --output ./dist/MyPackage.1.0.0.o8pkg

# 生成自签名证书并签名（不指定证书时自动生成临时证书）
o8pm cert generate "My Package Signer" --email "signer@example.com" --years 5 --output mycert.pfx
o8pm sign MyPackage.1.0.0.o8pkg --cert mycert.pfx

# 验证签名文件（.o8pkg.sig）
o8pm verify MyPackage.1.0.0.o8pkg

# 解包
o8pm unpack MyPackage.1.0.0.o8pkg ./MyPackage
```

## 📡 API 接口

API 版本 3.0.0，响应头包含 `X-API-Version` 与 `X-Powered-By`。

### 包管理接口 (`/v3`)

| 方法 | 路径 | 描述 |
|------|------|------|
| `GET` | `/v3/index.json` | 服务索引 |
| `GET` | `/v3/search?q=&language=&packageType=&skip=&take=&prerelease=` | 搜索包 |
| `GET` | `/v3/popular?language=&packageType=&take=` | 获取热门包 |
| `GET` | `/v3/package/{id}?version=&language=&packageType=` | 获取包信息 |
| `POST` | `/v3/package` | 上传/发布包（需 `CanUpload` 权限） |
| `DELETE` | `/v3/package/{id}/{version}` | 删除包 |
| `GET` | `/v3/package/{id}/{version}/download` | 下载包 |
| `GET` | `/v3/package/{id}/{version}/signature` | 获取包签名 |
| `GET` | `/v3/package/{id}/{version}/quality` | 获取质量评分 |
| `POST` | `/v3/package/{id}/{version}/quality/recalculate` | 重新计算单个包评分 |
| `POST` | `/v3/quality/recalculate-all` | 重新计算所有包评分 |
| `GET` | `/v3/package/{id}/{version}/dependencies/tree` | 依赖树 |
| `GET` | `/v3/package/{id}/{version}/dependencies/graph` | 依赖图 |
| `GET` | `/v3/package/{id}/{version}/dependencies/circular` | 循环依赖检测 |

### 签名与证书接口 (`/api/v3/signatures`)

| 方法 | 路径 | 描述 | 认证 |
|------|------|------|------|
| `GET` | `/api/v3/signatures/verify/{packageId}/{version}` | 验证包签名 | 匿名 |
| `POST` | `/api/v3/signatures/sign/{packageId}/{version}` | 签名包 | 需登录 |
| `GET` | `/api/v3/signatures/certificates/trusted` | 获取信任证书列表 | 匿名 |
| `POST` | `/api/v3/signatures/certificates/trusted` | 添加信任证书 | Admin |
| `DELETE` | `/api/v3/signatures/certificates/trusted/{thumbprint}` | 移除信任证书 | Admin |
| `POST` | `/api/v3/signatures/certificates/generate` | 生成证书 | 需登录 |
| `GET` | `/api/v3/signatures/certificates/export/{thumbprint}` | 导出证书 | 需登录 |

### 认证接口 (`/api/v1/auth`)

| 方法 | 路径 | 描述 |
|------|------|------|
| `GET` | `/api/v1/auth/me` | 当前用户信息（需登录） |
| `POST` | `/api/v1/auth/logout` | 登出（需登录） |
| `GET` | `/api/v1/auth/providers` | 可用的 OIDC 登录提供商 |
| `POST` | `/api/v1/auth/login/{provider}` | 启动外部登录流程（GitHub / Google / Custom） |
| `GET` | `/api/v1/auth/callback` | 外部登录回调 |

### 管理与统计接口

| 方法 | 路径 | 描述 |
|------|------|------|
| `GET` | `/api/v1/ApiKeys` | 获取 API 密钥列表 |
| `POST` | `/api/v1/ApiKeys` | 创建 API 密钥 |
| `DELETE` | `/api/v1/ApiKeys/{id}` | 撤销 API 密钥 |
| `POST` | `/api/v1/ApiKeys/validate` | 验证 API 密钥（匿名） |
| `GET` | `/api/v1/Statistics` | 服务统计信息 |
| `GET` | `/api/v1/Statistics/downloads/trend?days=30` | 下载趋势 |
| `GET` | `/health` | 健康检查（匿名） |

## 🔒 安全机制

### 身份认证

支持以下认证方式：

- **OIDC 外部登录**：GitHub、Google、自定义 OIDC 提供商（在 `Authentication:OIDC` 中配置）
- **API 密钥**：通过以下任一种请求头/参数传递

```bash
# Authorization Header
Authorization: Bearer <api_key>

# 自定义 Header
X-API-Key: <api_key>

# 查询参数
GET /v3/search?api_key=<api_key>
```

API 密钥支持作用域（默认 `package:read,package:write`），上传需要 `package:write` 或 `admin:all` 权限。

主要配置项：

```json
{
  "Api": {
    "RequireApiKey": false,
    "RequireAuthentication": true
  },
  "Authentication": {
    "AllowGuestUpload": false
  }
}
```

### 包签名验证

已完整实现，详见 [PACKAGE_SIGNING.md](PACKAGE_SIGNING.md)：

- RSA-2048 数字签名，支持 SHA256 / SHA512
- X.509 证书生成、导入、导出与信任列表管理
- 包完整性（校验和）验证
- 发布者信任校验：信任列表为空时拒绝，篡改字节后验证失败

```json
{
  "Security": {
    "EnablePackageSigning": false,
    "RequireTrustedCertificates": false,
    "ValidateCertificateChain": false,
    "EnableChecksumValidation": true,
    "AllowedHashAlgorithms": ["SHA256", "SHA512"]
  }
}
```

## 📊 包质量评分

质量评分服务按六个维度加权计算（总分 100）：

| 维度 | 权重 | 说明 |
|------|------|------|
| 完整性 (Completeness) | 25% | 描述、作者、许可证、项目地址、标签等元数据 |
| 稳定性 (Stability) | 15% | 版本稳定性相关指标 |
| 维护性 (Maintenance) | 15% | 更新频率等指标 |
| 安全性 (Security) | 20% | 签名、完整性等安全指标 |
| 社区 (Community) | 15% | 下载量、使用情况等 |
| 文档 (Documentation) | 10% | 文档完备程度 |

## 🗄️ 存储后端

通过 `Storage:ProviderType` 配置存储后端（详见 [STORAGE.md](STORAGE.md)）：

```json
{
  "Storage": {
    "ProviderType": "FileSystem",
    "FileSystem": { "RootPath": "packages" },
    "S3": { "Region": "us-east-1", "BucketName": "old8lang-packages" },
    "Minio": { "Endpoint": "localhost:9000", "BucketName": "old8lang-packages" },
    "AzureBlob": { "ConnectionString": "", "ContainerName": "old8lang-packages" }
  }
}
```

- **FileSystem**: 本地文件系统（默认）
- **AWS S3** / **MinIO** / **Azure Blob**: 需安装对应 NuGet 包并定义相应编译符号后启用

包存储布局：

```
{StoragePath}/
  {packageId}/
    {version}/
      {packageId}.{version}.o8pkg
      ...
```

## 🧪 测试

```bash
# 运行所有测试
dotnet test

# 运行特定测试类
dotnet test --filter "FullyQualifiedName~PythonPackageParserTests"
dotnet test --filter "FullyQualifiedName~TemplatePackageProtocolTests"
```

测试项目包含单元测试与集成测试：

- `UnitTests/PythonPackageParserTests.cs`: Python 包解析器
- `UnitTests/SimpleMultiLanguageTests.cs`: 多语言支持
- `UnitTests/MultiLanguagePackageManagementServiceTests.cs`: 多语言包管理服务
- `UnitTests/CorePackageServicesTests.cs`: 核心包服务
- `PackageSignatureTests.cs`: 包签名与证书
- `IntegrationTests/EndToEndPackageLifecycleTests.cs`: 端到端包生命周期
- `IntegrationTests/MultiLanguageApiControllerTests.cs`: 多语言 API 控制器
- `IntegrationTests/TemplatePackageProtocolTests.cs`: 模板包协议、类型隔离、发布者信任验证

集成测试使用 `WebApplicationFactory` 与临时 SQLite 数据库/文件存储。

## 📁 项目结构

```
Old8Lang.PackageManager/
├── Old8Lang.PackageManager.Core/        # 核心库
│   ├── Exceptions/                      # 异常类型
│   ├── Interfaces/                      # 接口定义
│   ├── Logging/                         # 日志
│   ├── Models/                          # 数据模型 (Package, PackageConfiguration, PackageSignature)
│   ├── Resilience/                      # 弹性重试策略 (Polly)
│   └── Services/                        # 核心服务实现
├── Old8Lang.PackageManager.Example/     # CLI 工具
│   ├── Program.cs                       # 命令分发入口
│   └── Commands/                        # add/remove/restore/search/pack/unpack/sign/verify/cert
├── Old8Lang.PackageManager.Server/      # 服务端
│   ├── Configuration/                   # 配置选项类
│   ├── Controllers/                     # Packages / Signatures / Auth / Admin
│   ├── Data/                            # EF Core DbContext
│   ├── Extensions/                      # 服务注册扩展
│   ├── Middleware/                      # API Key 认证、本地化中间件
│   ├── Migrations/                      # 数据库迁移
│   ├── Models/                          # 服务端实体与 DTO
│   ├── Resources/                       # 本地化资源 (en / zh-CN)
│   ├── Services/                        # 业务服务
│   └── Storage/                         # 存储提供程序
├── Old8Lang.PackageManager.Tests/       # 测试项目
├── frontend/                            # Web 界面 (Vue 3 + TypeScript)
│   ├── src/
│   │   ├── api/                         # API 客户端
│   │   ├── components/                  # 可复用组件（依赖图、质量徽章等）
│   │   ├── i18n/                        # 国际化 (en / zh-CN)
│   │   ├── router/                      # 路由与守卫
│   │   ├── stores/                      # Pinia 状态管理
│   │   ├── types/                       # TypeScript 类型
│   │   └── views/                       # Home/Search/Package/Upload/Profile/Docs/Login
│   └── Dockerfile
├── Dockerfile                           # 服务端镜像构建
├── docker-compose.yml                   # PostgreSQL + Redis + 后端 + 前端编排
├── deploy.sh                            # 部署脚本
└── docs: PACKAGE_SIGNING.md / SERVER.md / STORAGE.md / CONFIGURATION.md
```

## 🔮 未来规划

### 短期目标
- [x] 包签名验证系统
- [x] 包质量评分系统
- [x] 依赖关系可视化（依赖树/依赖图）
- [x] 项目模板包支持
- [x] 国际化支持（中/英文）
- [ ] PWA 离线支持
- [ ] 私有包源托管增强

### 中长期目标
- [ ] 更多语言支持（Java, Go, Rust）
- [ ] CI/CD 集成
- [ ] 跨语言依赖解析
- [ ] 智能包推荐
- [ ] 企业级权限管理
- [ ] 全球 CDN 分发网络

## 🤝 贡献指南

### 开发流程

1. **Fork 项目** 到您的 GitHub 账户
2. **创建功能分支**: `git checkout -b feature/amazing-feature`
3. **提交更改**: `git commit -m 'Add some amazing feature'`
4. **推送分支**: `git push origin feature/amazing-feature`
5. **创建 Pull Request**

### 代码规范

- 遵循 C# 编码规范（服务端），启用可空引用类型
- 遵循 ESLint + Stylelint 规范（前端）
- 添加单元测试覆盖新功能
- 更新相关文档

```bash
# 代码格式化
dotnet format Old8Lang.PackageManager.sln

# 前端检查
cd frontend && npm run lint && npm run lint:style
```

## 📄 许可证

本项目采用 [MIT 许可证](LICENSE) - 欢迎自由使用和修改。

## 🙏 致谢

感谢以下开源项目：

- **ASP.NET Core** - 现代化的 Web 框架
- **Entity Framework Core** - 轻量级 ORM
- **Scalar / Swashbuckle** - API 文档
- **Vue.js** - 渐进式 JavaScript 框架
- **Naive UI** - Vue 3 组件库
- **Tailwind CSS** - 实用优先的 CSS 框架
- **Polly** - 弹性重试策略
- **NuGet** - 包管理器设计的灵感来源

## 📞 支持与更多文档

- **包签名文档**: [PACKAGE_SIGNING.md](PACKAGE_SIGNING.md)
- **服务端文档**: [SERVER.md](SERVER.md)
- **存储后端文档**: [STORAGE.md](STORAGE.md)
- **配置文档**: [Old8Lang.PackageManager.Server/CONFIGURATION.md](Old8Lang.PackageManager.Server/CONFIGURATION.md)
- **核心库文档**: [Old8Lang.PackageManager.Core/README.md](Old8Lang.PackageManager.Core/README.md)
- **问题反馈**: [GitHub Issues](https://github.com/old8lang/o8pm/issues)

---

**开始使用 Old8Lang Package Manager，开启您的多语言包管理之旅！** 🎉
