---
id: mho82r0ip7v4
title: 运算节点
url: https://act.mihoyo.com/ys/ugc/tutorial/detail/mho82r0ip7v4
sourceURL: https://act.mihoyo.com/ys/ugc/tutorial/detail/mho82r0ip7v4
description: undefined
language: zh
scope: guide
crawledAt: 2026-11-06T05:18:25.774Z
---

# **一、通用**

## **1. 是否相等**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/7a1b057c-f1ac-42f1-b626-b01596c565c8.undefined)

**节点功能**

判断两个输入是否相等

部分参数类型有较为特殊的判定规则：

浮点数：浮点数采用近似相等进行比较，当两个浮点数小于一个极小值时，这两个浮点数认为相等。例如：2.0000001与2.0认为相等

三维向量：三维向量的x、y、z分别采用浮点数近似相等比较

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 布尔值 |   |

## **2. 数据类型转换**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/8034a771-a3a7-4f9d-a5ef-53188ed53278.undefined)

**节点功能**

将输入的参数类型转换为另一种类型输出。具体规则见基础概念-【基础数据类型之间的转换规则】

在客户端节点中对于浮点数转整数，会截尾取整

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 输入 | 泛型 |   |
| 出参 | 转换结果 | 泛型 |   |

## **3. 枚举匹配**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/5e8b260d-40ca-496d-a9fc-a387bb68d3f1.undefined)

**节点功能**

确认枚举的类型后，判断两个输入的值是否相等

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 枚举1 | 泛型 |   |
| 入参 | 枚举2 | 泛型 |   |
| 出参 | 结果 | 布尔值 | 相等输出“是”，不相等输出“否” |

# **二、数学**

## **1. 加法运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/db95388b-739a-4399-acb4-cb8db5f6ae7f.undefined)

**节点功能**

计算两个浮点数或整数的加法

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 泛型 |   |

## **2. 减法运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/5b5e5c07-72b0-49b1-b084-9b632cd81a97.undefined)

**节点功能**

计算两个浮点数或整数的减法

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 泛型 |   |

## **3. 乘法运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/14869915-68ab-46f0-a389-eec9b1f2f97c.undefined)

**节点功能**

乘法运算，支持浮点数乘法和整数乘法

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 泛型 |   |

## **4. 除法运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/c6e86b92-2102-46f7-83a9-a1b5ba398d18.undefined)

**节点功能**

除法运算，支持浮点数除法和整数除法。整数除法返回整除结果

除数不应为0，否则可能返回非法值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 泛型 |   |

## **5. 绝对值运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/0fb09c57-41fa-4637-ac26-9ac2c48ea0d8.undefined)

**节点功能**

返回输入的绝对值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 输入 | 泛型 |   |
| 出参 | 结果 | 泛型 |   |

## **6. 获取随机数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/a9e6500a-961d-496d-b607-38dd36a573da.undefined)

**节点功能**

获取一个大于等于下限，小于等于上限的随机数。注意该节点生成的随机数包含上下限

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 下限 | 泛型 |   |
| 入参 | 上限 | 泛型 |   |
| 出参 | 随机数 | 泛型 |   |

## **7. 三维向量夹角**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/2c36983c-48ad-4b31-a6d8-0ec2b6e36db2.undefined)

**节点功能**

计算两个三维向量之间的夹角，以角度输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量1 | 三维向量 |   |
| 入参 | 三维向量2 | 三维向量 |   |
| 出参 | 夹角(角度) | 浮点数 |   |

## **8. 三维向量模运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/088e1227-76a8-4bf4-af73-78cd9dbe738c.undefined)

**节点功能**

计算输入三维向量的模

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量 | 三维向量 |   |
| 出参 | 结果 | 浮点数 |   |

## **9. 三维向量缩放**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/b5f4e06d-6704-458d-a08d-b7a69f69f869.undefined)

**节点功能**

将输入的三维向量缩放后输出（三维向量数乘）

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 缩放倍率 | 浮点数 |   |
| 入参 | 三维向量 | 三维向量 |   |
| 出参 | 结果 | 三维向量 |   |

## **10. 三维向量旋转**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/0422824d-a23f-4529-be15-c6d36a6cb287.undefined)

**节点功能**

将被旋转的三维向量，按照旋转所表示的欧拉角进行旋转后返回结果

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 被旋转的三维向量 | 三维向量 |   |
| 入参 | 旋转 | 三维向量 |   |
| 出参 | 结果 | 三维向量 |   |

## **11. 三维向量加法**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/6b3b459b-a510-4569-8497-cbec07a010e9.undefined)

**节点功能**

计算两个三维向量的加法

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量1 | 三维向量 |   |
| 入参 | 三维向量2 | 三维向量 |   |
| 出参 | 计算结果 | 三维向量 |   |

## **12. 三维向量减法**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/7cbe18ea-b1e7-4bc0-9e28-d28256af6292.undefined)

**节点功能**

计算两个三维向量的减法

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量1 | 三维向量 |   |
| 入参 | 三维向量2 | 三维向量 |   |
| 出参 | 计算结果 | 三维向量 |   |

## **13. 三维向量内积**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/a189b7bc-46a7-40cc-adc4-924512a09383.undefined)

**节点功能**

计算两个输入三维向量的内积（点乘）

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量1 | 三维向量 |   |
| 入参 | 三维向量2 | 三维向量 |   |
| 出参 | 计算结果 | 浮点数 |   |

## **14. 三维向量外积**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/048c5c9a-9d43-4ef7-af1a-08a8614e3133.undefined)

**节点功能**

计算两个三维向量的外积（叉乘）

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量1 | 三维向量 |   |
| 入参 | 三维向量2 | 三维向量 |   |
| 出参 | 计算结果 | 三维向量 |   |

## **15. 方向向量转旋转**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/539a8960-9246-4d38-bfe4-a178c13bb634.undefined)

**节点功能**

给定向前向量和向上向量，转化为欧拉角

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 向前向量 | 三维向量 | 表示单位期望的朝向 |
| 入参 | 向上向量 | 三维向量 | 定义单位的上方向（用于确定旋转的旋转角度），默认值为世界坐标系Y轴正方向 |
| 出参 | 旋转 | 三维向量 |   |

## **16. 朝向转旋转**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/88d1ab0a-bb91-4b3d-a759-adf2ccbf4b08.undefined)

**节点功能**

将方向向量转化为欧拉角

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 朝向 | 三维向量 |   |
| 出参 | 旋转 | 三维向量 |   |

## **17. 拆分三维向量**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/c4c4a251-b069-4719-841b-c0da097d15e3.undefined)

**节点功能**

将三维向量的x、y、z分量输出为三个浮点数

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量 | 三维向量 |   |
| 出参 | X分量 | 浮点数 |   |
| 出参 | Y分量 | 浮点数 |   |
| 出参 | Z分量 | 浮点数 |   |

## **18. 正弦函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/faa7d92f-3d21-476d-b80e-008eccfe82f8.undefined)

**节点功能**

计算输入弧度的正弦

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 弧度 | 浮点数 |   |
| 出参 | 结果 | 浮点数 |   |

## **19. 余弦函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/1df83b49-8f5d-4fa1-af01-6278727fe2d6.undefined)

**节点功能**

计算输入弧度的余弦

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 弧度 | 浮点数 |   |
| 出参 | 结果 | 浮点数 |   |

## **20. 正切函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/3e8376e6-7e86-4210-aacb-723aabdda784.undefined)

**节点功能**

计算输入弧度的正切

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 弧度 | 浮点数 |   |
| 出参 | 结果 | 浮点数 |   |

## **21. 反正弦函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/02b5fa75-6290-439e-92ea-9e081c6aa3ad.undefined)

**节点功能**

计算输入的反正弦值，返回为弧度值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 输入 | 浮点数 |   |
| 出参 | 弧度 | 浮点数 |   |

## **22. 反余弦函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/6c79dc56-9301-47b9-9e7b-e9db5e12fc94.undefined)

**节点功能**

计算输入的反余弦值，返回为弧度值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 输入 | 浮点数 |   |
| 出参 | 弧度 | 浮点数 |   |

## **23. 反正切函数**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/a462f81e-4e93-41a8-8939-81485239a0af.undefined)

**节点功能**

计算输入的反正切值，返回为弧度值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 输入 | 浮点数 |   |
| 出参 | 弧度 | 浮点数 |   |

## **24. 三维向量归一化**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/fe9afc56-32b3-4bf2-bc9a-808ab7f7562a.undefined)

**节点功能**

将三维向量的长度归一化后输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 三维向量 | 三维向量 |   |
| 出参 | 结果 | 三维向量 |   |

## **25. 弧度转角度**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/81b03c32-a091-4fef-8db1-0b1bd9374261.undefined)

**节点功能**

将弧度值转为角度值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 弧度 | 浮点数 |   |
| 出参 | 角度 | 浮点数 |   |

## **26. 角度转弧度**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/e3c40375-f8ad-4ba4-99db-05f4e9f65915.undefined)

**节点功能**

将角度值转为弧度值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 角度 | 浮点数 |   |
| 出参 | 弧度 | 浮点数 |   |

## **27. 逻辑与运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/644418d3-9bc6-4204-95aa-4cf04c5bcea2.undefined)

**节点功能**

对输入的两个布尔值进行与运算后输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 条件1 | 布尔值 |   |
| 入参 | 条件2 | 布尔值 |   |
| 出参 | 结果 | 布尔值 |   |

## **28. 逻辑或运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/32885d7f-c7ac-47db-9939-ce906ab0fa53.undefined)

**节点功能**

对输入的两个布尔值进行或运算后输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 条件1 | 布尔值 |   |
| 入参 | 条件2 | 布尔值 |   |
| 出参 | 结果 | 布尔值 |   |

## **29. 逻辑非运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/2426b3a0-77cd-491e-9d6d-ca17558baadd.undefined)

**节点功能**

对输入的布尔值进行非运算后输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 条件 | 布尔值 |   |
| 出参 | 结果 | 布尔值 |   |

## **30. 逻辑异或运算**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/54898894-a977-49d3-a784-58a4c48fada8.undefined)

**节点功能**

对输入的两个布尔值进行异或运算后输出

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 条件1 | 布尔值 |   |
| 入参 | 条件2 | 布尔值 |   |
| 出参 | 结果 | 布尔值 |   |

## **31. 是否大于**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/0d74eb63-c177-4b63-ac7f-a814dd44c014.undefined)

**节点功能**

返回左值是否大于右值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 布尔值 |   |

## **32. 是否小于**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/5cb2231e-0189-41aa-8818-230563df0d1d.undefined)

**节点功能**

返回左值是否小于右值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 布尔值 |   |

## **33. 是否小于等于**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/9cf3aca1-7921-40c1-9e43-c840b5dff78f.undefined)

**节点功能**

返回左值是否小于等于右值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 布尔值 |   |

## **34. 是否大于等于**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/31176d6f-f391-4d68-ba02-8d7feb5b5968.undefined)

**节点功能**

返回左值是否大于等于右值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 |   | 泛型 |   |
| 入参 |   | 泛型 |   |
| 出参 | 结果 | 布尔值 |   |

## **35. 创建三维向量**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/616713db-5582-4523-a2ac-346d677113f0.undefined)

**节点功能**

根据x、y、z分量创建一个三维向量

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | X分量 | 浮点数 |   |
| 入参 | Y分量 | 浮点数 |   |
| 入参 | Z分量 | 浮点数 |   |
| 出参 | 三维向量 | 三维向量 |   |

## **36. 屏幕坐标转视口坐标**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/89bcd400-16f9-4ff6-b76d-8a6ce2cab50c.undefined)

**节点功能**

将屏幕坐标转换为视口坐标（归一化0-1），仅在超限模式可用

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 屏幕X | 浮点数 |   |
| 入参 | 屏幕Y | 浮点数 |   |
| 出参 | 视口X | 浮点数 |   |
| 出参 | 视口Y | 浮点数 |   |

## **37. 视口坐标转屏幕坐标**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/27927ff8-e7e6-43d2-8579-4c7c90d904f5.undefined)

**节点功能**

将视口坐标（归一化0-1）转换为屏幕坐标，仅在超限模式可用

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 视口X | 浮点数 |   |
| 入参 | 视口Y | 浮点数 |   |
| 出参 | 屏幕X | 浮点数 |   |
| 出参 | 屏幕Y | 浮点数 |   |

## **38. 屏幕坐标转世界坐标**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/40914ba4-fa6d-4ca9-8838-970a168a652f.undefined)

**节点功能**

将屏幕坐标加上深度值，转换为世界坐标，仅在超限模式可用

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 屏幕X | 浮点数 |   |
| 入参 | 屏幕Y | 浮点数 |   |
| 入参 | 深度值 | 浮点数 |   |
| 出参 | 世界坐标 | 三维向量 |   |

## **39. 世界坐标转屏幕坐标**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/429805d0-bc69-4296-a81a-651ceefd69fa.undefined)

**节点功能**

将世界坐标转换为屏幕坐标，仅在超限模式可用

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 世界坐标 | 三维向量 |   |
| 出参 | 屏幕X | 浮点数 |   |
| 出参 | 屏幕Y | 浮点数 |   |

# **三、列表**

## **1. 拼装列表**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/ed5c8f1d-c460-4efc-b6f8-1145013a0832.undefined)

**节点功能**

将多个类型相同的入参(至多10个)拼装为一个列表

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 出参 | 列表 | 泛型 | 拼装成的列表 |
| 入参 | 0~9 | 泛型 | 将至多10个参数拼装为一个列表 |

# **四、结构体**

## **1. 拼装结构体**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/35a43a89-4a65-4a19-a286-91e861a4ba51.undefined)

**节点功能**

将多个参数拼合为一个结构体类型的值

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 出参 | 结构体 | 结构体 |   |

## **2. 拆分结构体**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/ed18edb2-6ca2-423b-a51a-ed1a904ce3d5.undefined)

**节点功能**

获取指定结构体的所有参数

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 结构体 | 结构体 |   |

# **五、字典**

## **1. 拼装字典**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/727da7fd-e524-4258-aaab-fad1f2aeee45.undefined)

**节点功能**

将至多50个键值对拼合为一个字典

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 出参 | 字典 | 泛型 |   |
| 入参 | 键0~49 | 泛型 |   |
| 入参 | 值0~49 | 泛型 |   |

## **2. 建立字典**

![](https://act-webstatic.mihoyo.com/ugc-tutorial/knowledge/cn/zh-cn/mho82r0ip7v4/850f6ad1-f7d5-461e-9795-f41c2d933384.undefined)

**节点功能**

根据输入的键和值列表的顺序依次建立键值对。

此节点会按照键和值列表中较短的一个进行字典创建，多余的部分会被截断

如果键列表中存在重复值，则会创建失败，返回空字典

**节点参数**

| **参数类型** | **参数名** | **类型** | **说明** |
| --- | --- | --- | --- |
| 入参 | 键列表 | 泛型 |   |
| 入参 | 值列表 | 泛型 |   |
| 出参 | 字典 | 泛型 |   |
