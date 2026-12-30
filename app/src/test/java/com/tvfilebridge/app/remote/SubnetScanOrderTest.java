package com.tvfilebridge.app.remote;

import static org.junit.Assert.assertEquals;
import static org.junit.Assert.assertTrue;

import com.tvfilebridge.app.discovery.SubnetScanOrder;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;

import org.junit.Test;

public class SubnetScanOrderTest {

    @Test
    public void slash24OnlyHasThePhonesOwnBlock() {
        assertEquals(Collections.singletonList("192.168.4"), SubnetScanOrder.blocks("192.168.4.20", 24, "192.168.4.50"));
    }

    @Test
    public void slash16ReachesAPcInAnotherBlock() {
        List<String> blocks = SubnetScanOrder.blocks("172.20.1.125", 16, "172.20.1.126");

        assertEquals(256, blocks.size());
        assertEquals("172.20.1", blocks.get(0));
        assertTrue(blocks.indexOf("172.20.7") < 16);
    }

    @Test
    public void lastKnownBlockGoesFirst() {
        List<String> blocks = SubnetScanOrder.blocks("172.20.1.125", 16, "172.20.200.9");

        assertEquals(Arrays.asList("172.20.200", "172.20.1"), blocks.subList(0, 2));
    }

    @Test
    public void hintFromAnotherNetworkIsIgnored() {
        List<String> blocks = SubnetScanOrder.blocks("10.0.1.5", 23, "192.168.1.9");

        assertEquals(Arrays.asList("10.0.1", "10.0.0"), blocks);
    }

    @Test
    public void unusableAddressScansNothing() {
        assertTrue(SubnetScanOrder.blocks("", 16, null).isEmpty());
    }
}
