package org.wea.companion

import androidx.compose.foundation.layout.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.delay
import kotlinx.coroutines.launch
import kotlinx.coroutines.CancellationException

@Composable
internal fun PhoneControlCard(connected:Boolean) {
    var status by remember { mutableStateOf<PhoneControlStatus?>(null) }
    var busy by remember { mutableStateOf(false) }
    var feedback by remember { mutableStateOf("") }
    val scope=rememberCoroutineScope()
    suspend fun refresh(action:String) {
        if(busy || !connected) return
        busy=true
        try {
            val result=PhoneControlModule.request(action,status?.session)
            status=result
            if(action!="status")
                feedback=if(!result.ok) "操作未完全完成，请查看电脑状态" else if(action=="close-windows") "虚拟窗口已关闭" else "音频设置已同步"
        } catch(e:CancellationException) { throw e }
        catch(_:Exception) {
            status=null
            feedback="未收到电脑确认（可能需要新版 EXE）"
        } finally { busy=false }
    }
    LaunchedEffect(connected) {
        status=null
        feedback=""
        while(connected) {
            refresh("status")
            delay(if(status==null) 6000L else 1800L)
        }
    }
    Card(Modifier.fillMaxWidth()) {
        Column(Modifier.padding(16.dp),verticalArrangement=Arrangement.spacedBy(8.dp)) {
            Text("电脑联动",style=MaterialTheme.typography.titleMedium)
            Row(Modifier.fillMaxWidth(),horizontalArrangement=Arrangement.SpaceBetween,verticalAlignment=Alignment.CenterVertically) {
                Text("音频转发")
                Switch(checked=status?.enabled==true,enabled=connected && status!=null && !busy,
                    onCheckedChange={ enabled -> scope.launch { refresh(if(enabled) "audio-on" else "audio-off") } })
            }
            val s=status
            Text(when {
                !connected -> "等待电脑连接"
                s==null -> if(busy) "正在读取电脑状态" else "电脑尚未确认状态"
                s.switching -> "音频正在切换"
                s.running -> "音频正在转发到电脑"
                s.enabled -> "已允许音频转发，等待窗口"
                else -> "音频转发已关闭"
            })
            Button(onClick={ scope.launch { refresh("close-windows") } },
                enabled=connected && s!=null && s.windows>0 && !busy,modifier=Modifier.fillMaxWidth()) {
                Text("关闭所有虚拟窗口"+(s?.let { "（${it.windows}）" } ?: ""))
            }
            if(feedback.isNotBlank()) Text(feedback,style=MaterialTheme.typography.bodySmall)
        }
    }
}
