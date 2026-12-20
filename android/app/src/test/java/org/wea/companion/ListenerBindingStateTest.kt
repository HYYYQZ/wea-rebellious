package org.wea.companion

import org.junit.Assert.assertEquals
import org.junit.Test

class ListenerBindingStateTest {
    @Test fun foregroundObservesBindingAndBackgroundDetaches() {
        val binding = ListenerBindingState()
        val shown = mutableListOf<Boolean>()
        val foreground = binding.observe { shown.add(binding.isBound()) }
        binding.update(true)
        binding.update(false)
        assertEquals(listOf(false, true, false), shown)
        foreground.close()
        binding.update(true)
        assertEquals(listOf(false, true, false), shown)
        val resumed = binding.observe { shown.add(binding.isBound()) }
        assertEquals(listOf(false, true, false, true), shown)
        binding.update(false)
        assertEquals(false, shown.last())
        resumed.close()
    }
}
