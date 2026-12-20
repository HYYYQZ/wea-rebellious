package org.wea.syntheticnotificationtest

import android.Manifest
import android.app.Activity
import android.app.Notification
import android.app.NotificationChannel
import android.app.NotificationManager
import android.content.pm.PackageManager
import android.os.Build
import android.os.Bundle
import android.view.Gravity
import android.widget.Button
import android.widget.LinearLayout
import android.widget.TextView

/** Test-only launcher for one immutable synthetic notification; it never reads other packages. */
class SyntheticNotificationSourceActivity : Activity() {
    private lateinit var status: TextView
    private lateinit var sendButton: Button
    private val manager: NotificationManager by lazy { getSystemService(NotificationManager::class.java) }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        title = getString(R.string.app_name)
        createChannel()

        status = TextView(this).apply {
            text = "只发送一条固定合成通知；不读取其他应用通知。"
            textSize = 16f
            gravity = Gravity.CENTER
        }
        sendButton = Button(this).apply {
            text = "发送固定合成通知"
            setOnClickListener { requestPermissionOrPost() }
        }
        val clear = Button(this).apply {
            text = "清除测试通知"
            setOnClickListener {
                manager.cancel(SyntheticNotificationContract.NOTIFICATION_ID)
                sendButton.isEnabled = true
                status.text = "测试通知已清除。"
            }
        }
        setContentView(LinearLayout(this).apply {
            orientation = LinearLayout.VERTICAL
            gravity = Gravity.CENTER
            val padding = (24 * resources.displayMetrics.density).toInt()
            setPadding(padding, padding, padding, padding)
            addView(status, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
            addView(sendButton, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
            addView(clear, LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT)
        })
    }

    private fun requestPermissionOrPost() {
        if (Build.VERSION.SDK_INT >= 33 &&
            checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
        ) {
            status.text = "请在系统提示中允许本测试应用发通知；拒绝时不会发送。"
            requestPermissions(arrayOf(Manifest.permission.POST_NOTIFICATIONS), REQUEST_NOTIFICATIONS)
            return
        }
        postFixedNotification()
    }

    @Deprecated("Use the platform permission result callback for this test-only activity.")
    override fun onRequestPermissionsResult(requestCode: Int, permissions: Array<out String>, grantResults: IntArray) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults)
        if (requestCode != REQUEST_NOTIFICATIONS) return
        if (grantResults.firstOrNull() == PackageManager.PERMISSION_GRANTED) postFixedNotification()
        else status.text = "通知权限未授予；没有发送测试通知。"
    }

    private fun createChannel() {
        if (Build.VERSION.SDK_INT >= 26) {
            manager.createNotificationChannel(
                NotificationChannel(
                    SyntheticNotificationContract.CHANNEL_ID,
                    "WEA synthetic test",
                    NotificationManager.IMPORTANCE_DEFAULT
                )
            )
        }
    }

    private fun postFixedNotification() {
        val notification = Notification.Builder(this, SyntheticNotificationContract.CHANNEL_ID)
            .setSmallIcon(android.R.drawable.ic_dialog_info)
            .setContentTitle(SyntheticNotificationContract.TITLE)
            .setContentText(SyntheticNotificationContract.TEXT)
            .setAutoCancel(true)
            .build()
        manager.notify(SyntheticNotificationContract.NOTIFICATION_ID, notification)
        sendButton.isEnabled = false
        status.text = "已发送固定合成通知；没有读取其他应用通知。"
    }

    private companion object {
        const val REQUEST_NOTIFICATIONS = 1
    }
}
