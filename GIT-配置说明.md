# Git 配置与密钥说明（换对话/换环境后照着做）

## 一、仓库信息

- 仓库地址：https://github.com/123fa98/bombercrew-multiplayer
- SSH 地址：git@github.com:123fa98/bombercrew-multiplayer.git
- 分支：main
- GitHub 账号：123fa98（邮箱 123fa98vip@gmail.com）

## 二、SSH 密钥（已就绪，两套都能用）

### 1. 用户主密钥（推荐，系统默认读取）
- 私钥：`C:\Users\Administrator\.ssh\id_rsa`
- 公钥：`C:\Users\Administrator\.ssh\id_rsa.pub`
- 邮箱：123fa98vip@gmail.com

### 2. 工作区备用密钥
- 私钥：`D:\bc\WorkSpace\.ssh\id_rsa`
- 公钥：`D:\bc\WorkSpace\.ssh\id_rsa.pub`
- 邮箱：kingfa98@gmail.com

## 三、认证方式

用 **SSH**（不是 HTTPS），不需要 PAT 令牌。两种方式任选：

### 方式 A：系统默认密钥（最简单）
直接 `git push`，系统会自动用 `C:\Users\Administrator\.ssh\id_rsa`。

### 方式 B：指定工作区密钥
```powershell
$env:GIT_SSH_COMMAND = "ssh -i D:\bc\WorkSpace\.ssh\id_rsa"
git push
```

## 四、git 用户信息（已全局配置）

- user.name: 123fa98
- user.email: 123fa98vip@gmail.com

## 五、常见操作

```powershell
cd D:\bc\WorkSpace\bombercrew-multiplayer

# 查看状态
git status

# 提交
git add -A
git commit -m "说明"

# 推送
git push origin main

# 拉取
git pull origin main
```

## 六、编译项目

```powershell
cd D:\bc\WorkSpace\bombercrew-multiplayer\BomberCrewMultiplayer
dotnet build -c Release
```

产物：`bin\Release\BomberCrewMultiplayer.dll`（注意程序集名已从 BomberCrewDualMouse 改为 BomberCrewMultiplayer）
